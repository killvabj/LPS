using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using LPS.APS.Core.Dto;
using LPS.APS.Core.Entities.APS;
using LPS.APS.Scheduling.Algorithms;
using LPS.APS.Shared.Models;

namespace LPS.APS.Scheduling.Solvers;

/// <summary>
/// Phase 5: 压缩空隙与最终评价
/// 文档：《APS_V1_1号位有限产能排程开发实施包_v1.2_20260906_PI_Position执行起点上下文冻结对齐版.md》§六 Phase 5
///
/// 职责：
/// - 在不破坏高优先级交期的情况下：
///   * 减少不必要等待
///   * 减少 WIP
///   * 减少 Setup
///   * 提升利用率
///   * 避免过早生产
///   * 尽量保持计划稳定
/// </summary>
internal class PhaseFiveCompression
{
    /// <summary>
    /// 执行空隙压缩与最终评价
    /// 文档：§六 Phase 5
    /// 职责：在不破坏高优先级交期的情况下压缩空隙
    /// </summary>
        /// <summary>
    /// **P5 硬校验失败卷宗**（2026-12-10）：失败时把足够反查的事实落到一个 JSON。
    /// 目录取 `APS_P5_FAILURE_DIR`（未设则不写盘，零开销）；同时保留在内存供用例读取。
    /// </summary>
    internal static string? LastFailureDossierForTest { get; private set; }

    /// <summary>上一次 P5 里跨物料时序校正的耗时（毫秒），供用例/诊断读取。</summary>
    internal static double LastCrossMaterialRepairMs { get; private set; }

    /// <summary>最近一次跨物料重排被拒的真实原因（诊断用）。</summary>
    internal static string? LastReplanRefusal { get; private set; }

    /// <summary>跨物料校正内部的子段耗时（毫秒），供定位剩余热点。</summary>
    internal static readonly Dictionary<string, double> LastCrossRepairBreakdown = new(StringComparer.Ordinal);

    /// <summary>
    /// `LastCrossRepairBreakdown` 的并发闸（2026-12-11）。并行单测同时跑多个 P5 会并发写/清同一静态字典，
    /// 实测抛 `Operations that change non-concurrent collections must have exclusive access`。
    /// 写与清一律持锁；读走 <see cref="SnapshotCrossRepairBreakdown"/>。
    /// </summary>
    private static readonly object CrossRepairBreakdownGate = new();

    /// <summary>持锁拷贝一份供诊断打印。</summary>
    internal static Dictionary<string, double> SnapshotCrossRepairBreakdown()
    {
        lock (CrossRepairBreakdownGate)
        {
            return new Dictionary<string, double>(LastCrossRepairBreakdown, StringComparer.Ordinal);
        }
    }

    private static void AddBreakdown(string key, double ms)
    {
        double total;
        lock (CrossRepairBreakdownGate)
        {
            LastCrossRepairBreakdown.TryGetValue(key, out var cur);
            total = cur + ms;
            LastCrossRepairBreakdown[key] = total;
        }

        // 直接写进度文件：子段完成即出，不依赖测试打印时机。
        SolveProgressReporter.Report("XR", key, 0, 0, $"{total:F0}ms");
    }

    private const string FailureDossierDirVariable = "APS_P5_FAILURE_DIR";

public DomainSolveResult Compress(
        DomainSolveRequest request,
        InitialScheduleResult scheduleResult,
        RepairResult repairResult,
        DiagnosticsResult diagnostics,
        ConstraintContext constraints,
        CancellationToken cancellationToken = default)
    {
        SolveProgressReporter.ResetTimer();
        SolveProgressReporter.Report("Phase5", "Entry", 0, 10);

        // 合并所有已排程任务
        var allScheduledTasks = new List<FinalTaskDraft>();
        allScheduledTasks.AddRange(scheduleResult.ScheduledTasks);
        allScheduledTasks.AddRange(repairResult.RepairedTasks);

        // ── 2026-11-30：跨物料时序**最终一致性校正**（求解内，Phase5 入口）──
        //   【缺陷背景】`demandCompletion` 是「该需求自己排完那一刻」的快照；Phase4 修复他人时
        //     会把**共享 Stage 批**挪到更晚时隙，顺带把第三方需求的 Task 后移，而其父件早在 Phase2
        //     已按旧完工时间排定 ⇒ Phase5 硬校验报 `DEPORD` 并整域归零。
        //     实测（PV999682/CYL，r14541）：476,861 Task 中仅 1 条跨物料边违例，却让整域 0 任务；
        //     全量统计 434/75,905 需求的最终完工晚于 Phase2 记录值。
        //   【口径依据】冻结《1号位有限产能排程开发实施包 v1.0》§18.1「硬资源互斥被内部算法破坏」= 技术失败；
        //     §18.2「材料太晚」才是业务不可满足。本例子件已排出、父件只是排早了 ⇒ 属我方算法缺陷，
        //     必须**让硬约束真正成立**（0号位 20261124 §C：下界须在调度中实际约束父件），
        //     不得把技术失败伪装成业务结果。
        //   【做什么】遍历跨物料边，若 `父开工 < 子完工 + lag`，把父件整体后移到位；后移产生资源冲突时
        //     继续后推到空闲，并保持需求内工序顺序；多轮直至无违例（上限 8 轮防死循环）。
        //   【不做】不改数量/份额/未排判定；不产新 Task；不改任何原因码。
        var swCrossRepair = System.Diagnostics.Stopwatch.StartNew();
        RepairCrossMaterialInversions(allScheduledTasks, request, constraints);
        swCrossRepair.Stop();
        LastCrossMaterialRepairMs = swCrossRepair.Elapsed.TotalMilliseconds;
        SolveProgressReporter.Report("Phase5", "CrossMaterialRepair", 0, 10,
            $"{swCrossRepair.Elapsed.TotalMilliseconds:F0}ms");

        // ── 2026-10-28：Phase5 入口快照（**仅当宿主显式设 `APS_PHASE5_SNAPSHOT_DIR` 时执行**）──
        //   目的（用户 2026-10-28 要求）：一轮全量跑 71 分钟，其中 Phase1+Phase2+Phase4 约 43 分钟只是
        //   **产生 Phase5 的输入**。把这两份入参落盘后，Phase5 的 bug 可以**离线重放**——
        //   不连库、不重跑 Phase2，还能按需求切片（几秒一轮）。
        //   零 I/O 红线不变：环境变量未设 ⇒ `SnapshotPhase5Inputs` 第一行即返回，程序集行为逐字不变。
        SnapshotPhase5Inputs(allScheduledTasks, request, constraints, scheduleResult, repairResult);
        ProbeOverlaps("ENTRY", allScheduledTasks);   // 2026-11-14 探针：Phase2/4 交付时就有的重叠

        // ── R11-2（0号位 2026-10-28《R11_致1号位核查通知_新交付》§R11-2「可停止搜索」）──
        //   整改前：`PhaseFiveCompression.cs` 内 `CancellationToken` **0 命中** ⇒ Phase2/4 能被人工掐断，
        //   Phase5 一旦进入就**不可停**（PV190 实测 Phase5 单段跑 12 分钟仍不可中断）。
        //   整改：Run 的 token 从 `FiniteCapacitySolver.SolveAsync` 透传进来，在各主要阶段边界与
        //   **两个最贵的内层循环**（`CompactGaps` 主循环、`OptimizeSetupSequences` 资源×窗口循环）
        //   各设检查点。未取消时逐字不改任何取值语义。
        cancellationToken.ThrowIfCancellationRequested();

        // P1-05：Gap Compaction（§六 Phase 5 最小次级优化，Level 3——不破坏 Level 0 硬约束/Level 1 履约/Level 2 交期）。
        // 保序前向压实：把 Task 拉进更早的日历可用空档（减少不必要等待/减少 WIP/提升利用率）；
        // 仅严格增益才移动、绝不重排序（尽量保持计划稳定）；floor 含物料/Routing前序/跨物料子件/同PI连续份额/
        // 同资源前序占用（避免过早生产）；Setup 顺序不因保序压实恶化（FromMaterial 链不变），
        // 真正的 Setup 序列优化 = item1 夜间 FULL 有界搜索（待 2号位 规则通道）。
        // BACKWARD/MIXED 倒排 JIT 锚点即「避免过早生产」语义本身，V1 不做前向拉早。
        // 必须在 Shares/Dependency/硬校验/诊断之前执行，让下游看到压实后的最终时间。
        long swP5Compact = SolverDiagnostics.HotspotStart();
        SolveProgressReporter.Report("Phase5", "CompactGaps", 5, 10);
        CompactGaps(allScheduledTasks, request, constraints, cancellationToken);
        SolveProgressReporter.Report("Phase5", "CompactGapsDone", 6, 10);
        ProbeOverlaps("AFTER_COMPACT", allScheduledTasks);   // 压实后
        SolverDiagnostics.HotspotEnd(swP5Compact, SolverDiagnostics.Hotspot.Phase5CompactGaps);

        // P1-02 item1（夜间 FULL，v1.2 §14-§16）：单 Resource × 生产日窗口 × 固定锚点间可移动段的
        // 有界序列优化——Level 0-2 不恶化前提下减少段内 Setup 总时间（Level 3）。
        // 门控：仅 FULL Run（§17：白天 Candidate 局部优先，不做全天重排）且 FORWARD（与压实同口径）。
        long swP5Setup = SolverDiagnostics.HotspotStart();
        OptimizeSetupSequences(allScheduledTasks, request, constraints, cancellationToken);
        ProbeOverlaps("AFTER_SETUP", allScheduledTasks);   // Setup 序列优化后
        SolverDiagnostics.HotspotEnd(swP5Setup, SolverDiagnostics.Hotspot.Phase5SetupSeq);
        SolveProgressReporter.Report("Phase5", "SetupSeq", 1, 10);

        // ── N8-02（2026-10-17，1号位）：末端 Task × Demand 产出构成 —— 必须在**份额生成之前**算 ──
        //   原因：未排量 `U` 依赖 Demand 级已落定量，而份额的闭合目标（甲式）＝ `声明量 − 未排量`
        //   ⇒ 二者互为输入，必须先把「已落定量」这条**独立算路**跑完，再生成份额。
        //   `BuildTerminalContributions` 与 `GenerateAllocationShares` 共用同一次末端判定（逻辑只有一份）。
        // P0-04修复：传入 Phase2 的 Merge 份额血缘，保证合并批次的 Allocation→Task 份额闭合
        long swP5Terminal = SolverDiagnostics.HotspotStart();
        var terminalContributions = BuildTerminalContributions(
            allScheduledTasks, request, constraints, scheduleResult.AllocationTaskShare);

        // Demand 级已落定产出量 = 末端 Task 构成中该 Demand 的份额之和。
        var landedQtyByDemand = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var c in terminalContributions)
        {
            landedQtyByDemand[c.DemandKey] = landedQtyByDemand.GetValueOrDefault(c.DemandKey) + c.Qty;
        }
        SolverDiagnostics.HotspotEnd(swP5Terminal, SolverDiagnostics.Hotspot.Phase5Terminal);
        SolveProgressReporter.Report("Phase5", "Terminal", 2, 10);

        // ── 2026-11-20（本号位）**份额 / 末端构成 / Task 时刻电子账**（`APS_DUMP_SHARE_LEDGER=<path>`）──
        //   0号位 v1.8 §二 特别提醒要求：47 条由有 Task 变零 Task 必须给「按真实 Demand/Allocation 的去向 +
        //   **关联资源占用差异**」。`AllocationTaskShare` 属 Phase2 内部血缘、未在 DomainSolveResult 暴露 ⇒
        //   之前只能给到「U=0 + check#1」级证据。本出口把**同一份**内存事实原样落成电子账：
        //     · SHARE   行 = `AllocationTaskShare`（TaskId → DemandKey 份额）
        //     · TERMINAL 行 = 末端 Task 构成（Demand 已落定量按 Allocation 归属）
        //     · TASK    行 = 资源/工序/数量/起止（资源占用差异的原始依据）
        //   ⚠ 纯观测：环境变量未设 ⇒ 第一行即返回；不改任何判定、不写库。
        DumpShareAndTaskLedger(allScheduledTasks, terminalContributions, scheduleResult.AllocationTaskShare);

        // ── 0号位 v1.7 Q2 / P6（2026-11-19）：**执行批圆整增量留痕**（只入 Trace）──
        //   逐字口径：「V1 先使用已有的 Run/PV/执行批级诊断或 Trace 载体，记录正常生产圆整信息，
        //   不新增专门的 Issue 类别、不把差额记作未排或错误」「记录 … 各成员原始净量、原始合计量、
        //   向上圆整目标 …、实际排产量、圆整新增净量」。
        //   实现口径：Q_round = **执行净量 − 本 Task 的需求构成合计**（构成已是原始净量口径，
        //   含合批血缘；第二类独批时构成=Q_raw）。只在**末端 Task** 记一行 —— 同批 N 道工序共享同一净量，
        //   逐工序记会 N 倍重复。
        //   ⚠ 不写 `AllocationTaskShare`、不进 `UnscheduledTasks`、不产 Issue：圆整增量不是客户需求、
        //     不是缺口、不是可售库存（v1.7 Q2 末段逐字）。
        var compositionQtyByTask = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var c in terminalContributions)
        {
            compositionQtyByTask[c.TaskId] = compositionQtyByTask.GetValueOrDefault(c.TaskId) + c.Qty;
        }

        foreach (var traceTask in allScheduledTasks)
        {
            if (!compositionQtyByTask.TryGetValue(traceTask.FinalDraftId, out var rawComposition)) continue;
            var roundQty = traceTask.Quantity - rawComposition;
            if (roundQty <= 0.0001m) continue;   // 无圆整（或构成已等于执行量）⇒ 不留痕

            constraints.TraceNotes.Add(new SolveTraceNote
            {
                Key = traceTask.SourceDraftId,
                ReasonCode = "EXECUTION_QTY_ROUNDING",
                Message = $"执行批圆整增量：Task={traceTask.FinalDraftId}"
                        + $"｜批={traceTask.ExecutionBatchDraftKey ?? "-"}"
                        + $"｜执行净量={traceTask.Quantity}"
                        + $"｜原始需求承接={rawComposition}"
                        + $"｜圆整增量={roundQty}"
                        + "（只作生产量：不记需求份额、不记未排、不伪造库存；0号位 v1.7 Q2）",
                Level = "Info"
            });
        }

        // 第5轮修复：TaskDependency必须在硬校验之前生成，以便校验Dependency约束
        // P0-13修复：生成 TaskDependency（基于 Routing 工序依赖关系）
        long swP5Deps = SolverDiagnostics.HotspotStart();
        var taskDependencies = GenerateTaskDependencies(allScheduledTasks, request, constraints);
        SolverDiagnostics.HotspotEnd(swP5Deps, SolverDiagnostics.Hotspot.Phase5Deps);

        // P0-04（0号位 2026-10-08 §七）：未排程需求集合（Phase2 未排 ∪ Phase4 未修）——
        //   数量闭合校验据此区分「已完全排定（必须**严格**闭合）」与「部分执行批失败（允许小于，但**绝不允许放大**）」。
        // ⚠ 本集合**只被 `ValidateHardResult` 的第 8 项消费**（= 本文件「8. P0-04 … 最终物理数量闭合」，
        //   判据 `unscheduledDemandKeys.Contains(...)`）；**第 1～7 项与本集合无关**。
        //   2026-10-16（2号位《Phase5 最小出口处理会签…》§1.4 ①）补注：避免被误读成「未排程需求可豁免全部硬校验」。
        long swP5Unsched = SolverDiagnostics.HotspotStart();
        var unscheduledDemandKeysForValidation = new HashSet<string>(
            scheduleResult.UnscheduledDemandKeys, StringComparer.Ordinal);
        unscheduledDemandKeysForValidation.UnionWith(repairResult.StillUnscheduledKeys);
        // 0号位 v1.7 Q4 / N-05（2026-11-19）：被 PI/Stage 合法上限**部分排产**的需求 ——
        //   已有 Task（Σ已排 < 声明量）⇒ 与「部分执行批失败」同款合法例外：允许 Σ<Q，绝不允许 Σ>Q。
        unscheduledDemandKeysForValidation.UnionWith(scheduleResult.PiLegalQuantityCapped.Keys);

        // ── M-1（2026-10-16，2号位《Phase5 最小出口处理会签…》§1.2；我方同件答复 §二.3 接受）──
        //   未排程清单 `UnscheduledTasks` 的组装**整体前移**到硬校验**之前**。
        //   原因：冻结 `U-003`（规则清单 v1.9 `:193`「按 Demand 及 Run/PlanVersion 真实闭合…**不得丢数**」）
        //     与 `09 v2.0:67`（「任何伪Task、**数量消失**、硬规则突破都**阻断主链验收**；**解释延期不豁免**」）
        //     要求失败出口也**必须携带真实未排量**；若硬校验失败时整载荷清零，未排量会被一并抹掉
        //     ⇒ `FinalTask=0 且 Unscheduled=0`（= 当前踩 `U-003` 的形态）。
        //   ⇒ 组装前移后，失败出口（下方 M-2）可携带真实未排量。
        // 收集未排程需求
        var unscheduledTasks = new List<UnscheduledTaskResult>();

        // ── N8-02（2026-10-17，0号位 第二十轮 §三.3／§三.4 ＋ 2号位《N8-02口径确认》§四）──
        //   未排量 U 必须**带数量**出口：`U-003`（规则清单 v1.9 `:193`「应排／已排／未排按 Demand 及
        //   Run/PlanVersion **真实闭合**（如 1000/800/200）…**不得丢数**」）要求「部分已排」可读回；
        //   只给键不给量，下游只能按「完全未排」去猜。
        //   口径：`U_D = NetOutputQty_D − 该 Demand 的已落定产出量`（≥ 0），
        //     其中「已落定产出量」= `landedQtyByDemand`（来自 `GenerateAllocationShares` 的
        //     **末端 Task 构成**拆解），**不是** `AllocationTaskShare` 行之和 —— 后者 DTO **不带 DemandKey**。
        //   ⚠ 不得反推：份额侧（S）与未排侧（U）是两条独立算路，任一侧漏记都会被
        //     `ValidateHardResult` 第 1 项的三量等式 `ΣShare + ΣU == ΣQ` 抓住。
        var declaredQtyByDemand = request.LogicalProductionDemands
            .GroupBy(d => d.LogicalDemandKey, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Sum(d => d.NetOutputQty), StringComparer.Ordinal);

        // ── 2026-10-22（2号位《PI法定量门禁适用对象与硬失败明细出口 v1.1》§四.1/§四.2）──
        //   【缺口属实】批策略硬失败的**原因文本**只留在 `InitialScheduleResult` 的三个 `internal` 列表里，
        //     跨不过契约：`UnscheduledTaskResult.Reason` 是**值域封闭的原因码**
        //     （`BATCH_POLICY_MISSING` / `BATCH_POLICY_CONFLICT` / `BATCH_POLICY_STATE_UNAVAILABLE`），
        //     把自由文本塞进去会破坏码域（0号位 2026-10-13 §六：Solver 原始值与正式 15 码是**异域**）。
        //   【出口不加字段】改走**已有载体** `ConstraintContext.TraceNotes`
        //     → `DomainSolveResult.SolveTraceNotes`（**成功态与失败态都导出**：见 `Compress` 两处出口的
        //       `SolveTraceNotes = constraints.TraceNotes`），2号位 原样落库即可，`DomainSolveResult` **无需新增成员**。
        //   【键】`Key = LogicalDemandKey`（与 `UnscheduledTasks[].DraftId` 同键域，可直接 join）；
        //     `ReasonCode` = 该需求出口的**原因码**（同一值，便于按码分组）；`Message` = 明细正文。
        //   ⚠ 只在**有明细**时才登记 ⇒ 泛化原因（如「Phase 2 初始排程失败，Phase 4 修复未成功」）不产噪声。
        var batchPolicyDetailByDemandKey = new Dictionary<string, string>(StringComparer.Ordinal);
        void IndexBatchPolicyDetail(List<string> entries)
        {
            foreach (var entry in entries)
            {
                // 形态统一为 `[{LogicalDemandKey}] {原因文本}`
                //（`PhaseTwoInitialScheduler` 四处写法一致：`:719` / `:731` / `:826` / `:830`）
                if (entry.Length < 3 || entry[0] != '[') continue;
                var close = entry.IndexOf(']');
                if (close <= 1 || close + 1 >= entry.Length) continue;
                batchPolicyDetailByDemandKey.TryAdd(
                    entry.Substring(1, close - 1),
                    entry.Substring(close + 1).Trim());
            }
        }
        IndexBatchPolicyDetail(scheduleResult.BatchPolicyConflicts);
        IndexBatchPolicyDetail(scheduleResult.BatchPolicyMissingDemandKeys);
        IndexBatchPolicyDetail(scheduleResult.BatchPolicyUnavailableDemandKeys);
        // 2026-11-29（0号位 主账 v1.20 §5 A2）：r14507 把 PI 契约待核需求从
        //   `BatchPolicyConflicts` / `BatchPolicyMissingDemandKeys` **移出**到本列 ⇒ 若不在此登记，
        //   这些需求在 Phase5 的未排明细里会**丢掉人可读原因**（detail=null），聚合计数也会把
        //   「PI 契约待核」误读成「Batch 策略冲突」。本行是该列在生产路径上的**真实读者**之一。
        IndexBatchPolicyDetail(scheduleResult.BatchPolicyPiContractPendingDemandKeys);

        // ── 2026-10-22（我方 2026-10-22 回执 §4.2）：`QuantityAuthority` 缺值**汇总**留痕 ──
        //   `null` = 2号位 **尚未填**（过渡期）⇒ 1号位 沿用现状（带 PI 号即进 PI 法定量门禁），
        //   不逐需求登记、不因缺值把需求判死。
        //   为什么只登记**一条**：16k 档需求里若有上万条缺值，逐条 TraceNote 会把明细出口整个淹掉，
        //   而这条信息本身只回答「装载链有没有跑满」这一个是非题。
        var quantityAuthorityAbsent = 0;
        foreach (var d in request.LogicalProductionDemands)
        {
            if (d.QuantityAuthority is null) quantityAuthorityAbsent++;
        }
        if (quantityAuthorityAbsent > 0)
        {
            constraints.TraceNotes.Add(new SolveTraceNote
            {
                Key = string.Empty,
                ReasonCode = "QUANTITY_AUTHORITY_ABSENT",
                Message = $"本 Run 共 {quantityAuthorityAbsent} 条需求的 QuantityAuthority 为 null（2号位 装载未填）："
                        + "已按现状处理（带 PI 号即进 PI 法定量门禁），不因缺值判死。"
                        + "该值应随装载链跑满后逐条有值；本项长期非 0 表示装载侧未接线。",
                Level = "Warning"
            });
        }

        decimal ComputeUnscheduledQty(string demandKey)
        {
            declaredQtyByDemand.TryGetValue(demandKey, out var declaredQty);
            landedQtyByDemand.TryGetValue(demandKey, out var landedQty);
            var unscheduledQty = declaredQty - landedQty;
            return unscheduledQty > 0m ? unscheduledQty : 0m;
        }

        // P0-03（0号位 2026-10-08 §六）：同一需求可能**同时**出现在 Phase2 未排程表与 Phase4 未修复表
        //   ⇒ 出口必须**去重**，否则一个需求被报两次（错误的最终结果）。
        var reportedUnscheduled = new HashSet<string>(StringComparer.Ordinal);
        void ReportUnscheduled(string demandKey, string reason, string? extraDetail = null)
        {
            if (reportedUnscheduled.Add(demandKey))
            {
                unscheduledTasks.Add(new UnscheduledTaskResult
                {
                    DraftId = demandKey,
                    Reason = reason,
                    UnscheduledQty = ComputeUnscheduledQty(demandKey)
                });

                // 明细正文出口（载体见上：`SolveTraceNotes`）。码不变，只补人可读正文。
                // 正文来源优先级：批策略明细（Phase2 已产）> 本处按根因现场算出的明细（如日历覆盖不足）。
                //   ⇒ 批策略硬失败时不叠加日历正文：那时日历覆盖率不解释「为什么没排下」。
                var detail = batchPolicyDetailByDemandKey.TryGetValue(demandKey, out var batchDetail)
                             && !string.IsNullOrWhiteSpace(batchDetail)
                    ? batchDetail
                    : extraDetail;

                if (!string.IsNullOrWhiteSpace(detail))
                {
                    constraints.TraceNotes.Add(new SolveTraceNote
                    {
                        Key = demandKey,
                        ReasonCode = reason,
                        Message = detail,
                        Level = "Warning"
                    });
                }
            }
        }

        // ── 2026-10-20 二十六刀：未排清单里三处「每条需求全表扫一遍」改成**索引建一次** ──
        //   改前每条未排需求要做：①`RepairedTasks.Any`（O(R)）②`allScheduledTasks.Any`（O(N)）
        //   ③三张根因判定各自的 `LogicalProductionDemands.FirstOrDefault`（O(D)，且三处各扫一遍）。
        //   16k 档 U=2561、N≈2.2 万 ⇒ 光是这些重复扫就吃掉未排清单段的绝大部分。
        //   改后各建一次索引、逐键 O(1)。**语义逐字不变**：
        //     · `FirstOrDefault` 取的是**列表里第一条**命中 ⇒ `TryAdd` 按列表序只留首条，
        //       未命中/键为 null 时仍回退到同一个 `FirstOrDefault`（见三张判定的实现）；
        //     · `Any(t => t.SourceDraftId == key)` ≡ `HashSet<string>.Contains(key)`（键为 null 时同样成立）。
        var demandByLogicalKey = new Dictionary<string, LogicalProductionDemand>(StringComparer.Ordinal);
        foreach (var d in request.LogicalProductionDemands)
        {
            if (d.LogicalDemandKey is not null) demandByLogicalKey.TryAdd(d.LogicalDemandKey, d);
        }

        var repairedSourceDraftIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in repairResult.RepairedTasks) repairedSourceDraftIds.Add(t.SourceDraftId);

        var scheduledSourceDraftIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in allScheduledTasks) scheduledSourceDraftIds.Add(t.SourceDraftId);

        long swP5UnschedP2 = SolverDiagnostics.HotspotStart();

        // ── 2026-10-28：未排程归因里的两处「字典当列表扫」──
        //   原实现每判一条未排程需求，都要对 `request.RoutingOperations`（PV190 实测 87,093 行）做一次全表 `Where`，
        //   再对 `constraints.OperationResourceEligibility` 做一次全表 `Where`
        //   ⇒ 成本 = 未排程需求数 × 87,093，以及 未排程需求数 × 每需求工序数 × 资格键数。
        //   `dotnet-stack` 实测（run36，Phase5 跑到 300 秒时连采 6 次）：6/6 停在 `IsCalendarCoverageInsufficient`，
        //   其中 5/6 是 `WhereEnumerableIterator` 在扫 `OperationResourceEligibility`。
        //   修法：路由工序按 (MaterialId, RoutePathKey) 一次分桶（桶内再按原谓词过滤）；
        //   资格字典**本来就以 `EligibilityLookupKey` 为键** ⇒ 原来那五个字段的 `Where` 就是一次命中，见下。
        //   ⚠ `RoutePathKey.Of` 把 null `RouteCode` 归一化为 `string.Empty`，与 P1 建路由图的
        //     `PhaseOneConstraintBuilder.cs:586` / `:874` 同一个归一化口径（原谓词 `string.Equals` 遇 null 恒 false，
        //     而 `chosenPath.RouteCode` 由 `RoutePathKey.Of` 构造、永不为 null ⇒ 只有「双方都是 null」这一种情形有差，
        //     此时新实现与 P1 的图口径一致，视为对齐而非回归）。
        var routingOpsByMaterialRoutePath = request.RoutingOperations
            .GroupBy(op => (MaterialId: op.MaterialId, Path: RoutePathKey.Of(op.RouteCode, op.PathId)))
            .ToDictionary(g => g.Key, g => g.ToList());

        // Phase 2 未排程的需求
        foreach (var demandKey in scheduleResult.UnscheduledDemandKeys)
        {
            if (!repairedSourceDraftIds.Contains(demandKey))
            {
                // ── 0号位 v1.7 Q4 / N-06（2026-11-19）：PI/Stage 合法上限 = 0 ⇒ 整条未排 ──
                //   这是**正常业务未排**，出口原因必须写真实根因（不得降格成「Phase 2 初始排程失败」），
                //   也不得进 `BatchPolicyHardFailures`（那不是批次策略硬失败）。
                if (scheduleResult.PiLegalQuantityBlocked.TryGetValue(demandKey, out var piBlockedDetail))
                {
                    ReportUnscheduled(demandKey, "PI_LEGAL_QTY_OVER_LIMIT", piBlockedDetail);
                    continue;
                }

                // ── P0-01 / P0-02（0号位 2026-10-08 §四 / §五）：硬业务失败优先归属 ──
                //   `BATCH_POLICY_MISSING` / `BATCH_POLICY_CONFLICT` 是**硬失败类别**，
                //   不得被降格成「Phase 2 初始排程失败」这类泛化原因（§十二 要求 Reason 逐字可判）。
                if (scheduleResult.BatchPolicyHardFailures.TryGetValue(demandKey, out var hardFailureReason))
                {
                    ReportUnscheduled(demandKey, hardFailureReason);
                    continue;
                }

                // 最小B：缺失生产部门 Context 的需求，Reason 单独标识
                var missingDept = IsMissingDepartmentContext(demandKey, demandByLogicalKey, request, constraints);
                // B-1（0号位 2026-09-29 裁决 §2.3）：StageSeq 全序冲突的需求，Reason 单独标识
                var stageSeqConflict = IsStageSequenceConflict(demandKey, demandByLogicalKey, request, constraints);
                // C-1（0号位 2026-09-28 裁决 §11.3）：真实资源日历覆盖不足 ⇒ Reason 单独标识。
                // 排在两个「配置类」根因之后：缺部门 / StageSeq 冲突是更具体的根因，优先归属。
                // 2026-10-22（2号位 回执 §四）：判定同时算出**逐资源**诊断正文（首个 ResourceId + 计数 +
                //   缺行/窗长两档拆分），只在「日历」真是选中根因时随 TraceNote 导出；不抢其它根因。
                var calendarCoverageInsufficient = IsCalendarCoverageInsufficient(
                    demandKey, demandByLogicalKey, request, constraints,
                    routingOpsByMaterialRoutePath, out var calendarDetail);

                string reason;
                string? reasonDetail = null;
                if (missingDept)
                {
                    reason = "MISSING_PRODUCTION_DEPARTMENT_CONTEXT";
                    // 2026-11-03：此前本分支**不产明细** ⇒ 2,143 行全是「无明细」，数据方只有 DraftId。
                    //   现在补上「物料 + 缺哪个 Stage + 该物料现有部门」，可直接定位要补哪一行。
                    //   纯文案，不改 Reason、不改判定。
                    reasonDetail = BuildMissingDepartmentDetail(
                        demandKey, demandByLogicalKey, request, constraints);
                }
                else if (stageSeqConflict)
                {
                    reason = "STAGE_SEQUENCE_CONFLICT";
                }
                else if (calendarCoverageInsufficient)
                {
                    reason = "CALENDAR_COVERAGE_INSUFFICIENT";
                    reasonDetail = calendarDetail;
                }
                else
                {
                    // ── 2026-11-09 FULL-04 整改：**不得用中文阶段日志当生产原因** ──
                    //   依据 0号位 2026-10-12 §5.3 裁决：`UnscheduledTaskResult.Reason` 是 **Solver 诊断输入**，
                    //   2号位 负责分类转存；1号位 义务是「可区分的诊断类别 + 未满足数量 + 真实约束证据」。
                    //   原文 `"Phase 2 初始排程失败，Phase 4 修复未成功"` 是**算法内部中文阶段日志**，
                    //   已被该裁决明令禁止。改为稳定机器可读类别（**非 15 码**，0号位 本轮明确「不捏造 15 码」）。
                    //   人可读正文仍由下方 `phase2BlockDetail` → `SolveTraceNote` 承载，信息量不减。
                    reason = "PHASE2_INITIAL_SCHEDULE_FAILED";

                    // ── 2026-10-25（响应 2号位《单域可复现样本与自查方式》§7.1）──
                    //   `Reason` **一个字不改**（既有归属结果零变化），只补**人可读正文**：
                    //   Phase2 现在会把自己是哪条出口退出来的写进 `Phase2BlockedDetails`。
                    //   「槽位检索 0 次」到底是「物料不足 / 无合格资源 / 没有工序 / 批未落定」，
                    //   这四种指向完全相反的方向 —— 没有这段正文就只能猜。
                    //   ⚠ 只在**这一条泛化 `else`** 上补；硬失败 / 缺部门 / StageSeq / 日历 四条更具体的
                    //     根因**不叠加**（那时 Phase2 出口正文不解释「为什么没排下」）。
                    if (scheduleResult.Phase2BlockedDetails.TryGetValue(demandKey, out var phase2BlockDetail)
                        && !string.IsNullOrWhiteSpace(phase2BlockDetail))
                    {
                        reasonDetail = phase2BlockDetail;
                    }

                    // ── 2026-12-02（0号位 v2.6 §2 I-07「A-2 失败原因下沉」落地）──
                    //   字段级根因：第一拒绝 / 最终根因 / 级联来源 / 候选多原因 / 证据等级 / 技术预算退出。
                    //   ⚠ 这里**只读 Phase2 当场写入的结构化字段**，不做文本解析、不按码名猜；
                    //   对外 `Reason` 仍是 `PHASE2_INITIAL_SCHEDULE_FAILED`（15 码不动），
                    //   结构化根因经既有 `SolveTraceNote`（决策说明层）导出，不新增 Core 字段。
                    if (scheduleResult.Phase2BlockDiagnostics.TryGetValue(demandKey, out var blockDiag)
                        && blockDiag is not null)
                    {
                        var evidenceNote = DescribePhase2Evidence(blockDiag);
                        reasonDetail = (reasonDetail is null ? evidenceNote : reasonDetail + "｜" + evidenceNote);

                        constraints.TraceNotes.Add(new SolveTraceNote
                        {
                            Key = demandKey ?? string.Empty,
                            ReasonCode = blockDiag.RootCauseCode,
                            // 技术未求解/预算停止**不升级为 Error**：不冒充业务结论。
                            Level = "Warning",
                            Message = $"未排根因（Phase2 结构化）：第一拒绝={blockDiag.FirstRejectionCode}；"
                                + $"最终根因={blockDiag.RootCauseCode}；"
                                + $"级联来源={blockDiag.CascadeSourceDemandKey ?? "无"}；"
                                + $"候选多原因={string.Join("/", blockDiag.CandidateRejectionCodes)}；"
                                + $"技术预算退出={blockDiag.BudgetExhausted}；"
                                + $"证据等级={DescribeEvidenceLevel(blockDiag.EvidenceLevel)}。"
                                + "⚠ 技术未求解 ≠ 产能不足/业务不可行；缺证标未知。"
                        });
                    }
                }

                ReportUnscheduled(demandKey, reason, reasonDetail);
            }
        }

        SolverDiagnostics.HotspotEnd(swP5UnschedP2, SolverDiagnostics.Hotspot.Phase5UnschedP2);

        // ── 0号位 v1.7 Q4 / N-05（2026-11-19）：PI/Stage 合法上限导致的**部分排产** ──
        //   与「Phase2 完全未排」分列：这些需求**有 Task 落定**，但原需求净量更大。
        //   `UnscheduledQty = 声明量 − 已落定构成量`（原始净量口径，不是执行量口径）
        //     ⇒ 例：原始 14.754、合法上限 14 ⇒ 已排 14、未排 0.754、圆整增量 0。
        //   Reason 用门禁同一类别 `PI_LEGAL_QTY_OVER_LIMIT`（正常业务未排，非技术 ERROR）。
        //   放在 Phase4 未排循环**之前**：同一需求的 Part4 泛化原因不得抢走本次真实根因。
        foreach (var piCapped in scheduleResult.PiLegalQuantityCapped)
        {
            ReportUnscheduled(piCapped.Key, "PI_LEGAL_QTY_OVER_LIMIT", piCapped.Value);
        }

        long swP5UnschedP4 = SolverDiagnostics.HotspotStart();
        // Phase 4 仍未排程的需求
        foreach (var demandKey in repairResult.StillUnscheduledKeys)
        {
            string reason;
            if (scheduleResult.BatchPolicyHardFailures.TryGetValue(demandKey, out var hardFailureReason))
            {
                // 硬失败（缺策略 / 无合法切分）—— Phase4 已按 §五 拒绝修复，出口仍报硬失败类别。
                reason = hardFailureReason;
            }
            else if (scheduledSourceDraftIds.Contains(demandKey))
            {
                // P0-03（§六）：**部分**执行批已落定（Phase2 成功的批仍在最终集合里）、其余仍未排下
                //   —— 必须区别于「完全没排下」，否则「失败批没排出来」会被「需求已修复」掩盖。
                //   判据取**最终任务集合**而非 `RepairedTasks`：Phase2 成功的批不在 `RepairedTasks` 里，
                //   只看 `RepairedTasks` 会把「Phase2 落了一批 / Phase4 一批没修成」误报成「完全没排下」。
                reason = "PHASE4_PARTIAL_BATCH_UNSCHEDULED";
            }
            else
            {
                reason = "PHASE4_REPAIR_FAILED";
            }

            ReportUnscheduled(demandKey, reason);
        }

        SolverDiagnostics.HotspotEnd(swP5UnschedP4, SolverDiagnostics.Hotspot.Phase5UnschedP4);

        long swP5UnschedAgg = SolverDiagnostics.HotspotStart();
        // ── 生成 AllocationTaskShare（追溯 Allocation → Task 的份额）──
        //   放在未排量 U 组装**之后**：闭合目标取**甲式** `声明量 − 未排量`（见 `GenerateAllocationShares` 注释），
        //   故必须先知道 U。
        //   U 的归属键域：`UnscheduledTaskResult.DraftId` = `LogicalDemandKey`
        //   （2号位《N8-02口径确认与UnscheduledQty落码 v1.0》§四.1 逐字要求）。
        var allocationSeqByDemandKey = request.LogicalProductionDemands
            .GroupBy(d => d.LogicalDemandKey, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().AllocationSequence, StringComparer.Ordinal);

        var unscheduledQtyByAllocation = new Dictionary<long, decimal>();
        foreach (var unscheduled in unscheduledTasks)
        {
            // ⚠ 只累计**正**未排量：`≤ 0` 的行语义上「已完全落定」，不参与闭合目标下调。
            if (unscheduled.UnscheduledQty <= 0m) continue;
            if (!allocationSeqByDemandKey.TryGetValue(unscheduled.DraftId, out var unscheduledAllocSeq)) continue;
            unscheduledQtyByAllocation[unscheduledAllocSeq] =
                unscheduledQtyByAllocation.GetValueOrDefault(unscheduledAllocSeq) + unscheduled.UnscheduledQty;
        }
        SolverDiagnostics.HotspotEnd(swP5UnschedAgg, SolverDiagnostics.Hotspot.Phase5UnschedAgg);
        SolverDiagnostics.HotspotEnd(swP5Unsched, SolverDiagnostics.Hotspot.Phase5Unsched);

        // ── 2026-11-14 定向埋点（默认关闭；`APS_P5_TRACE_DEMAND` 未设 ⇒ 一条语句即返回）──
        //   用途：某条需求「Phase2 已记未排」但 Phase5 的 U 仍是 0 时，一次打清它落在哪一步。
        try
        {
            var p5TraceKey = Environment.GetEnvironmentVariable("APS_P5_TRACE_DEMAND");
            if (!string.IsNullOrWhiteSpace(p5TraceKey))
            {
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                var inP2 = scheduleResult.UnscheduledDemandKeys.Contains(p5TraceKey);
                var inP4 = repairedSourceDraftIds.Contains(p5TraceKey);
                var taskCount = allScheduledTasks.Count(t => t.SourceDraftId == p5TraceKey);
                var unsRow = unscheduledTasks.FirstOrDefault(u => u.DraftId == p5TraceKey);
                declaredQtyByDemand.TryGetValue(p5TraceKey, out var dq);
                landedQtyByDemand.TryGetValue(p5TraceKey, out var lq);
                allocationSeqByDemandKey.TryGetValue(p5TraceKey, out var allocSeq);

                var line = $"[{DateTime.Now:O}] P5 key={p5TraceKey}"
                    + $" inP2Unsched={inP2} inP4Repaired={inP4} scheduledTaskCount={taskCount}"
                    + $" declared={dq.ToString("G29", inv)} landed={lq.ToString("G29", inv)}"
                    + (unsRow is null
                        ? " unsRow=none"
                        : $" unsRowQty={unsRow.UnscheduledQty.ToString("G29", inv)} unsRowReason={unsRow.Reason}")
                    + $" allocSeq={allocSeq} allocU={unscheduledQtyByAllocation.GetValueOrDefault(allocSeq).ToString("G29", inv)}"
                    + $" unscheduledTasksCount={unscheduledTasks.Count}"
                    + $" p2UnschedCount={scheduleResult.UnscheduledDemandKeys.Count}"
                    + $" p4UnschedCount={repairResult.StillUnscheduledKeys.Count}";

                var traceOut = Environment.GetEnvironmentVariable("APS_P5_TRACE_OUT");
                if (string.IsNullOrWhiteSpace(traceOut))
                {
                    traceOut = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "p5_trace.txt");
                }
                System.IO.File.AppendAllText(traceOut, line + Environment.NewLine);
            }
        }
        catch
        {
            // 埋点失败绝不影响跑批
        }

        long swP5Shares = SolverDiagnostics.HotspotStart();
        var allocationShares = GenerateAllocationShares(
            allScheduledTasks, terminalContributions, request, unscheduledQtyByAllocation);
        SolverDiagnostics.HotspotEnd(swP5Shares, SolverDiagnostics.Hotspot.Phase5Shares);
        SolveProgressReporter.Report("Phase5", "Shares", 3, 10);

        // 第4轮Item 10：Phase5最终硬约束校验（§十一）
        long swP5Validate = SolverDiagnostics.HotspotStart();
        var validationResult = ValidateHardResult(
            allScheduledTasks, allocationShares, taskDependencies, request, constraints,
            unscheduledDemandKeysForValidation, scheduleResult.AllocationTaskShare, unscheduledTasks,
            // v1.9 §6.2 / H2：把 PI 累计账（含逐需求归属）带进硬校验，局部撤销时同事务扣回。
            piLedgerSource: scheduleResult);
        SolverDiagnostics.HotspotEnd(swP5Validate, SolverDiagnostics.Hotspot.Phase5Validate);
        SolveProgressReporter.Report("Phase5", "Validate", 4, 10);
        static List<object> BuildLineageRows(InitialScheduleResult sr, string taskId)
        {
            var rows = new List<object>();
            if (sr.AllocationTaskShare.TryGetValue(taskId, out var lin) && lin is not null)
            {
                foreach (var x in lin) rows.Add(new { x.DemandKey, x.ShareQty });
            }
            return rows;
        }

        static IEnumerable<string> shareOverTasksKeys(
            List<FinalTaskDraft> tasksList, List<AllocationTaskShare> sharesList)
            => sharesList
                .GroupBy(x => x.FinalDraftId)
                .Where(g => tasksList.Any(t => t.FinalDraftId == g.Key
                                               && g.Sum(x => x.ComponentQty) > t.Quantity + 0.001m))
                .SelectMany(g => tasksList.Where(t => t.FinalDraftId == g.Key).Select(t => t.SourceDraftId));

        if (!validationResult.IsValid)
        {
            // ── **P5 判负全量卷宗**（2026-12-10）：任何硬校验失败都留足反查事实。
            //   只写 `APS_P5_FAILURE_DIR`（未设则零开销）；写盘失败绝不影响判定。
            try
            {
                var shareByTask = allocationShares
                    .GroupBy(x => x.FinalDraftId)
                    .ToDictionary(g => g.Key, g => g.Sum(x => x.ComponentQty));
                var declaredByDemand = request.LogicalProductionDemands
                    .ToDictionary(d => d.LogicalDemandKey, d => d.NetOutputQty);
                var uByDemand = unscheduledTasks
                    .GroupBy(u => u.DraftId)
                    .ToDictionary(g => g.Key, g => g.Sum(x => x.UnscheduledQty));

                // 2026-12-10：**先建两张索引**，否则下面「每需求 × 每份额 × 全任务 Any」是三次方，
                //   真实域 151,720 需求实测会跑 20 分钟以上（本轮 21 分钟卡点的真正原因）。
                var taskToDemand = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var t in allScheduledTasks)
                {
                    if (t?.FinalDraftId is string fid && t.SourceDraftId is string src)
                        taskToDemand[fid] = src;
                }

                var shareByDemandKey = new Dictionary<string, decimal>(StringComparer.Ordinal);
                var sharesByTaskList = new Dictionary<string, List<AllocationTaskShare>>(StringComparer.Ordinal);
                foreach (var x in allocationShares)
                {
                    if (taskToDemand.TryGetValue(x.FinalDraftId, out var dk))
                        shareByDemandKey[dk] = shareByDemandKey.GetValueOrDefault(dk) + x.ComponentQty;
                    if (!sharesByTaskList.TryGetValue(x.FinalDraftId, out var sl))
                        sharesByTaskList[x.FinalDraftId] = sl = new List<AllocationTaskShare>();
                    sl.Add(x);
                }

                var demandRows = request.LogicalProductionDemands.Select(d =>
                {
                    var share = shareByDemandKey.GetValueOrDefault(d.LogicalDemandKey);
                    var u = uByDemand.GetValueOrDefault(d.LogicalDemandKey);
                    var rows = allScheduledTasks
                        .Where(t => t.SourceDraftId == d.LogicalDemandKey)
                        .Take(50)
                        .Select(t => new
                        {
                            t.FinalDraftId, t.OperationCode, t.Quantity,
                            t.PlannedStartTime, t.PlannedEndTime,
                            share = allocationShares.Where(x => x.FinalDraftId == t.FinalDraftId)
                                                     .Sum(x => x.ComponentQty)
                        }).ToList();
                    return new
                    {
                        key = d.LogicalDemandKey, declared = d.NetOutputQty, share, u,
                        diff = share + u - d.NetOutputQty,
                        tasks = rows
                    };
                }).Where(x => x.diff != 0m).Take(200).ToList();

                // ── 证据区：出事需求用到的原始输入行（让 2/5号位 可直接按图索骥）──
                // K06: keep the actual rejecting edge before unrelated samples.
                // Diagnostic only: never use the message to decide business eligibility.
                var actualFailureKeys = (validationResult.ErrorMessage ?? string.Empty)
                    .Split('|')
                    .Where(p => p.StartsWith("parent=", StringComparison.Ordinal)
                             || p.StartsWith("child=", StringComparison.Ordinal))
                    .Select(p => p.Substring(p.IndexOf('=') + 1))
                    .Where(p => !string.IsNullOrEmpty(p)).Distinct(StringComparer.Ordinal).ToList();
                var failingKeys = actualFailureKeys.Concat(demandRows.Select(x => x.key))
                    .Concat(shareOverTasksKeys(allScheduledTasks, allocationShares))
                    .Concat(unscheduledTasks.Select(u => u.DraftId))
                    .Distinct().Take(50).ToList();
                var externalChecks = new List<object>();
                var evidence = failingKeys.Select(key =>
                {
                    var d = request.LogicalProductionDemands.FirstOrDefault(x => x.LogicalDemandKey == key);
                    if (d is null) return (object)new { key, found = false };
                    var pi = d.ProductionInstructionNo;
                    var piFacts = request.PiRemainingFacts
                        .Where(x => x.ProductionInstructionNo == pi && x.MaterialId == d.MaterialId).ToList();
                    var baseLines = request.PiStageQuantityBaselines
                        .Where(x => x.ProductionInstructionNo == pi && x.MaterialId == d.MaterialId).ToList();
                    var matRows = request.MaterialConstraints
                        .Where(x => x.MaterialId == d.MaterialId && x.FactoryId == d.FactoryId).ToList();
                    var ops = request.RoutingOperations.Where(x => x.MaterialId == d.MaterialId).ToList();
                    var lt = request.StageLeadTimes.Where(x => x.MaterialId == d.MaterialId).ToList();
                    var missing = new List<string>();
                    void Need(bool ok, string table, string owner, string what, string actual)
                    {
                        if (ok) return;
                        missing.Add(table + "(" + what + ")");
                        externalChecks.Add(new
                        {
                            owner,
                            table,
                            key = new
                            {
                                PI = pi, MaterialId = d.MaterialId, FactoryId = d.FactoryId,
                                Stage = d.StartStageCode, DemandKey = d.LogicalDemandKey
                            },
                            expected = what,
                            actual
                        });
                    }

                    if (!string.IsNullOrEmpty(pi))
                    {
                        Need(baseLines.Count > 0, "PiStageQuantityBaselines", "2号位",
                            "存在该 PI×物料×Stage 的合法自由量行", "0 行");
                        Need(piFacts.Count > 0, "PiRemainingFacts", "2号位",
                            "存在该 PI×物料的剩余事实", "0 行");
                    }

                    Need(ops.Count > 0, "RoutingOperations", "2号位",
                        "该物料有工序行", "0 行");
                    if (!d.IsContinuation)
                    {
                        Need(matRows.Count > 0, "MaterialConstraints", "5号位/2号位",
                            "该物料×厂有可用供给片", "0 行");
                    }
                    return (object)new
                    {
                        key,
                        found = true,
                        demand = new
                        {
                            d.MaterialId, d.FactoryId, d.ProductionInstructionNo, d.NetOutputQty,
                            d.StartStageCode, d.StartOperationCode, d.IsContinuation, d.ContinuationKey,
                            d.RouteCode, d.PathId, d.AllocationSequence
                        },
                        piFacts,
                        piBaselines = baseLines,
                        materialConstraints = matRows.Take(50).ToList(),
                        routingOps = ops.Select(x => new { x.OperationCode, x.StageCode, x.StandardDuration, x.SetupTime }).ToList(),
                        leadTimes = lt,
                        missingFacts = missing,
                        attribution = missing.Count > 0 ? "OBSERVATION_ONLY（缺行观察，不是契约缺陷或Owner判定）" : "OBSERVATION_ONLY（有行不证明输入完整）"
                    };
                }).ToList();

                // Full-precision, untruncated ledger evidence for the rejecting child only.
                // Existing failure dossier is already env-gated; do not modify any live ledger.
                object? k06EdgeEvidence = null;
                var failureMessage = validationResult.ErrorMessage ?? string.Empty;
                try
                {
                if (failureMessage.StartsWith("K06_SHARED_SUPPLY_UNREACHED|", StringComparison.Ordinal))
                {
                    var fields = failureMessage.Split('|');
                    var parent = fields.FirstOrDefault(x => x.StartsWith("parent=", StringComparison.Ordinal))?.Substring(7);
                    var child = fields.FirstOrDefault(x => x.StartsWith("child=", StringComparison.Ordinal))?.Substring(6);
                    if (!string.IsNullOrEmpty(parent) && !string.IsNullOrEmpty(child))
                    {
                        var pairTasks = allScheduledTasks.Where(t => t.SourceDraftId == parent || t.SourceDraftId == child).ToList();
                        var pairIds = new HashSet<string>(pairTasks.Select(t => t.FinalDraftId), StringComparer.Ordinal);
                        k06EdgeEvidence = new
                        {
                            parent, child,
                            rawCheck = failureMessage,
                            edges = constraints.CrossMaterialEdges.Where(x => x.Key.Item2 == child)
                                .Select(x => new { parent = x.Key.Item1, child = x.Key.Item2, rows = x.Value }).ToList(),
                            committedByEdge = constraints.SharedSupplyCommittedByEdge.Where(x => x.Key.Item2 == child)
                                .Select(x => new { parent = x.Key.Item1, child = x.Key.Item2, qty = x.Value }).ToList(),
                            consumedQty = constraints.SharedSupplyConsumedQty.Where(x => x.Key == child)
                                .Select(x => new { child = x.Key, qty = x.Value }).ToList(),
                            consumedBySource = constraints.SharedSupplyConsumedBySource.Where(x => x.Key.Item1 == child)
                                .Select(x => new { child = x.Key.Item1, source = x.Key.Item2, qty = x.Value }).ToList(),
                            committedByParentSource = constraints.SharedSupplyCommittedByParentSource.Where(x => x.Key.Item2 == child)
                                .Select(x => new { parent = x.Key.Item1, child = x.Key.Item2, source = x.Key.Item3, qty = x.Value }).ToList(),
                            timeline = SharedSupplyLedger.BuildTimelineForDemand(request, allScheduledTasks, child, constraints)
                                .Select(x => new { x.SourceId, x.At, x.Qty }).ToList(),
                            demands = request.LogicalProductionDemands.Where(x => x.LogicalDemandKey == parent || x.LogicalDemandKey == child).ToList(),
                            tasks = pairTasks,
                            shares = allocationShares.Where(x => pairIds.Contains(x.FinalDraftId)).ToList(),
                            dependencies = taskDependencies.Where(x => pairIds.Contains(x.UpstreamFinalDraftId) || pairIds.Contains(x.DownstreamFinalDraftId)).ToList(),
                            note = "Owner Task subset; shared member lineage and original ATS must be reconciled separately. Not a feasibility verdict."
                        };
                    }
                }
                }
                catch (Exception ex)
                {
                    k06EdgeEvidence = new { captureFailed = true, error = ex.Message };
                }
                var dossier = new
                {
                    generatedAt = DateTime.Now.ToString("O"),
                    k06EdgeEvidence,
                    runId = request.ScheduleRunId,
                    planVersionId = request.PlanVersionId,
                    domainKey = request.DomainKey,
                    check = validationResult.ErrorMessage,
                    evidence,
                    externalChecks,
                    counts = new
                    {
                        tasks = allScheduledTasks.Count,
                        shares = allocationShares.Count,
                        unscheduled = unscheduledTasks.Count,
                        demands = request.LogicalProductionDemands.Count
                    },
                    sums = new
                    {
                        sumQty = allScheduledTasks.Sum(t => t.Quantity),
                        sumShare = allocationShares.Sum(x => x.ComponentQty),
                        sumU = unscheduledTasks.Sum(u => u.UnscheduledQty),
                        sumDeclared = request.LogicalProductionDemands.Sum(d => d.NetOutputQty)
                    },
                    shareOverTasks = allScheduledTasks
                        .Where(t => shareByTask.TryGetValue(t.FinalDraftId, out var sh) && sh > t.Quantity + 0.001m)
                        .Take(200)
                        .Select(t => new
                        {
                            t.FinalDraftId, t.SourceDraftId, t.StageCode, t.OperationCode, t.Quantity,
                            t.ResourceId, t.ExecutionBatchDraftKey,
                            t.PlannedStartTime, t.PlannedEndTime,
                            share = shareByTask[t.FinalDraftId],
                            // 该任务的**全部**份额行（谁分的、分了多少）
                            shares = (sharesByTaskList.TryGetValue(t.FinalDraftId, out var sl2)
                                      ? sl2
                                      : new List<AllocationTaskShare>())
                                .Select(x => new { x.AllocationSequence, x.ComponentQty }).ToList(),
                            // 合批血缘（P2 登记的 Task → Demand/Qty）
                            lineage = BuildLineageRows(scheduleResult, t.FinalDraftId),
                            // 涉及 Allocation 的 Q/U
                            allocations = (sharesByTaskList.TryGetValue(t.FinalDraftId, out var sl3)
                                      ? sl3
                                      : new List<AllocationTaskShare>())
                                .Select(x => x.AllocationSequence).Distinct()
                                .Select(seq => new
                                {
                                    seq,
                                    q = request.LogicalProductionDemands
                                        .Where(d => d.AllocationSequence == seq).Sum(d => d.NetOutputQty),
                                    u = unscheduledTasks.Where(u => u.DraftId ==
                                            request.LogicalProductionDemands
                                                .FirstOrDefault(d => d.AllocationSequence == seq)?.LogicalDemandKey)
                                        .Sum(u => u.UnscheduledQty)
                                }).ToList()
                        }).ToList(),
                    demandMismatch = demandRows,
                    unscheduled = unscheduledTasks.Take(200)
                        .Select(u => new { u.DraftId, u.UnscheduledQty, u.Reason }).ToList(),
                    traceNotes = constraints.TraceNotes.Take(500)
                        .Select(n => new { n.Key, n.ReasonCode, n.Level, n.Message }).ToList(),
                    // 资源重叠（同资源非零时长任务两两重叠的前 200 对）
                    overlaps = allScheduledTasks
                        .Where(t => t.ResourceId.HasValue && t.PlannedEndTime > t.PlannedStartTime)
                        .GroupBy(t => t.ResourceId!.Value)
                        .SelectMany(g =>
                        {
                            var ordered = g.OrderBy(t => t.PlannedStartTime).ToList();
                            var hits = new List<object>();
                            for (var i = 1; i < ordered.Count
                                            && hits.Count < 200; i++)
                            {
                                if (ordered[i].PlannedStartTime < ordered[i - 1].PlannedEndTime)
                                {
                                    hits.Add(new
                                    {
                                        resource = g.Key,
                                        a = ordered[i - 1].FinalDraftId,
                                        aSource = ordered[i - 1].SourceDraftId,
                                        aOp = ordered[i - 1].OperationCode,
                                        aStart = ordered[i - 1].PlannedStartTime,
                                        aEnd = ordered[i - 1].PlannedEndTime,
                                        b = ordered[i].FinalDraftId,
                                        bSource = ordered[i].SourceDraftId,
                                        bOp = ordered[i].OperationCode,
                                        bStart = ordered[i].PlannedStartTime,
                                        bEnd = ordered[i].PlannedEndTime
                                    });
                                }
                            }
                            return hits;
                        }).Take(200).ToList(),
                    // 重复任务身份（同一 FinalDraftId 多条）
                    duplicateTaskIds = allScheduledTasks
                        .GroupBy(t => t.FinalDraftId)
                        .Where(g => g.Count() > 1)
                        .Take(200)
                        .Select(g => new { id = g.Key, count = g.Count() })
                        .ToList(),
                    // 未排原因分布（按 Reason 汇总条数与数量）
                    unscheduledByReason = unscheduledTasks
                        .GroupBy(u => u.Reason)
                        .Select(g => new { reason = g.Key, count = g.Count(), qty = g.Sum(x => x.UnscheduledQty) })
                        .ToList(),
                    ledgerCounts = new
                    {
                        edge = constraints.SharedSupplyCommittedByEdge.Count,
                        qty = constraints.SharedSupplyConsumedQty.Count,
                        source = constraints.SharedSupplyConsumedBySource.Count,
                        parentSource = constraints.SharedSupplyCommittedByParentSource.Count
                    },
                    ledgerSums = new
                    {
                        edge = constraints.SharedSupplyCommittedByEdge.Values.Sum(),
                        qty = constraints.SharedSupplyConsumedQty.Values.Sum(),
                        source = constraints.SharedSupplyConsumedBySource.Values.Sum(),
                        parentSource = constraints.SharedSupplyCommittedByParentSource.Values.Sum()
                    },
                    snapshotDir = Environment.GetEnvironmentVariable("APS_PHASE5_SNAPSHOT_DIR")
                };

                var json = System.Text.Json.JsonSerializer.Serialize(dossier,
                    new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
                LastFailureDossierForTest = json;

                // **失败必落盘**：判负不入库，进程内数据会丢 —— 默认写系统临时目录，
                //   `APS_P5_FAILURE_DIR=off` 才关闭；设了目录则写到该目录。
                // 只对**真实运行**默认落盘：合成夹具（PlanVersionId 很小、无 ScheduleRunId）不写，
                // 否则全量单测每跑一次就往 TEMP 堆文件；需要时仍可用环境变量强制指定目录。
                var looksReal = request.ScheduleRunId.HasValue || request.PlanVersionId >= 1000;
                var configured = Environment.GetEnvironmentVariable(FailureDossierDirVariable);
                if (looksReal && !string.Equals(configured, "off", StringComparison.OrdinalIgnoreCase))
                {
                    var dir = string.IsNullOrWhiteSpace(configured)
                        ? System.IO.Path.Combine(System.IO.Path.GetTempPath(), "aps_p5_failures")
                        : configured!;
                    System.IO.Directory.CreateDirectory(dir);
                    var name = $"p5_failure_{request.PlanVersionId}_{DateTime.Now:yyyyMMdd_HHmmss}.json";
                    var path = System.IO.Path.Combine(dir, name);
                    System.IO.File.WriteAllText(path, json);
                    // 同时把路径写进 Trace（随失败态 TraceNotes 一起被上层收集）。
                    constraints.TraceNotes.Add(new SolveTraceNote
                    {
                        Key = string.Empty,
                        ReasonCode = "PHASE5_FAILURE_DOSSIER",
                        Message = "P5 判负卷宗已落盘：" + path,
                        Level = "Error"
                    });
                }
            }
            catch
            {
                // 诊断绝不影响判定。
            }

            return new DomainSolveResult
            {
                Success = false,
                // §2.3（2026-10-12，2号位《技术事项汇总回执》§五 / §九#2）：加**可解析前缀** `[Phase5]`，
                //   并把 Batch Policy 硬失败明细一并并入（2号位 已确认接受语义变更、请求稳定前缀以便日后拆列）。
                ErrorMessage = ComposeErrorMessage(
                    $"[Phase5] 硬约束校验失败: {validationResult.ErrorMessage}", null, scheduleResult),
                IsRoughCut = false,
                // ── M-2（2026-10-16，2号位《Phase5 最小出口处理会签…》§1.2；我方同件答复 §二.3 按**我方口径**接受）──
                //   失败态**保留 `UnscheduledTasks`（U）**，其余四列表**整组清零**。
                //   保留 U 的依据：`U-003`（规则清单 v1.9 `:193`「不得丢数」）／`09 v2.0:67`（「数量消失…阻断主链验收，
                //     解释延期不豁免」）—— 失败出口必须能**按 Demand 读回真实未排量**（2号位 §五 的证据链依赖此项）。
                //   其余四列表属「正式结果」，失败态不得发布（`Pegging v1.6 §17.4`「当前 Domain 不能发布」）。
                //   ⚠ **不采用** 2号位 §1.2 的字面判据（「只要 §17.4 那两条硬错误不触发，就可保留」）：
                //     `§17.4` 的硬错误实为**八条**（本仓副本 `:754-761`），且 `07 v5.1.13:3731`「各 `ShareQty` 之和
                //     **不得超过** `Task.Quantity`」是**另一条独立红线**（= check #3）；按那两条判会放过 check #3。
                //   ⇒ 判据取 2号位 §1.2 末句自己的口径：「要么整组一致，要么整体不发布」⇒ 除 U 外整组清零。
                FinalTasks = Array.Empty<FinalTaskDraft>(),
                AllocationShares = Array.Empty<AllocationTaskShare>(),
                UnscheduledTasks = unscheduledTasks,
                PhysicalPeggingDrafts = Array.Empty<FinalTaskPeggingDraft>(),
                ExplanationFacts = Array.Empty<ScheduleExplanationFact>(),
                // B.2：硬约束校验失败路径同样导出已收集的追溯（失败原因本身即求解过程上下文）
                SolveTraceNotes = constraints.TraceNotes,
                Summary = new SolveSummary
                {
                    // M-2：与保留的 `UnscheduledTasks` 保持一致（不变量 `TotalDrafts = ScheduledCount + UnscheduledCount`）。
                    //   正式结果（`FinalTasks` / `AllocationShares`）已清零 ⇒ `ScheduledCount = 0`；
                    //   未排量如实保留 ⇒ `TotalDrafts = UnscheduledCount = unscheduledTasks.Count`。
                    TotalDrafts = unscheduledTasks.Count,
                    ScheduledCount = 0,
                    UnscheduledCount = unscheduledTasks.Count,
                    ElapsedMs = 0,
                    IssueCount = 0,
                    UsedRoughCut = false
                }
            };
        }

        // ── check #5 物料不足/未闭合的构成需求 → 追加进未排清单（U-003 不得丢数）；其余 Task 已正常保留 ──
        //   2026-11-19：U 的数量已在 ValidateHardResult 内**按「被删 share 的 ComponentQty」算好**
        //   （每 seq 的 ΔU == ΔShare，与删除份额严格对平）。此处**直接追加**——即便该需求也在
        //   Phase2/4/日历未排清单里，也必须叠加上这批被删 share 的量，否则 ΣShare+ΣU 缺这块、
        //   内存 Inv2（PeggingOrchestrator:12279）判不过。in-memory Inv2 是按 seq 求和（非 MAX），两条叠加正确。
        if (validationResult.MaterialInsufficientUnscheduled is { Count: > 0 } materialInsufficient)
        {
            unscheduledTasks.AddRange(materialInsufficient);
        }

        // P0-03+P0-15修复：区分技术失败与业务Unscheduled
        // 技术失败：Routing非法、数量闭合错误、硬资源约束破坏 → Success=false
        // 业务结果：产能不足、物料太晚、DueDate无法满足 → Success=true + Unscheduled
        bool technicalFailure = scheduleResult.TechnicalFailure;
        string? errorMessage = technicalFailure ? scheduleResult.TechnicalFailureReason : null;

        // ── §2.3（2026-10-12，2号位《技术事项汇总回执》§五 / §九#2）：批策略硬失败明细并入 `ErrorMessage` ──
        //   2号位 已确认接受「`ErrorMessage` 语义由『Phase5 硬约束校验失败』扩为『多类原因公共兜底』」，
        //   并要求**可解析前缀**（`[Phase5] … | [Technical] … | [BatchPolicy] …`）以便日后按类拆列。
        //   ⚠ 本段**不改出口 ReasonCode 值域**（冻结 15 码）：被 PI 合法量门禁拦下的需求，出口仍报
        //     `BATCH_POLICY_CONFLICT` / `BATCH_POLICY_MISSING`；本段只补**人可读明细**，使
        //     `PI_LEGAL_QTY_CONTRACT_PENDING` 这类真实原因**不再只留在零读者的 `BatchPolicyConflicts` 里**。
        //   ⚠ 本段在 `Success=true`（业务未排下）时**也可能非空** —— 这是 2号位 明确接受的口径变更。
        var composedErrorMessage = ComposeErrorMessage(
            null,
            errorMessage is null ? null : $"[Technical] {errorMessage}",
            scheduleResult);

        // P1-03修复：Phase4 可能改变 Resource/Start/End，Phase3 的旧诊断结果已过时。
        // 在最终任务集合上重跑 Phase3 诊断，保证 ExplanationFacts 与最终修复结果一致。
        // 2026-11-06 顾问复核（纯观测）：这一段此前**完全没有计时**，是 Phase5 残差的主嫌。
        //   Run 999401：JS 残差 30 分 36 秒 vs 首次 Phase3 30 分 33 秒（差 0.15%）、
        //   QT 残差 15 分 38 秒 vs 15 分 37 秒（差 0.10%）—— 几乎同长，但此前只是推断。
        //   本槽 = 二次诊断本身的墙钟；外层 `Phase3DiagnoseTotal` 会再累加一次 ⇒ 其**次数**直接证实「调了两次」。
        var swP5FinalDiagnose = SolverDiagnostics.HotspotStart();
        var finalDiagnostics = new PhaseThreeDiagnostics().Diagnose(
            request,
            new InitialScheduleResult { ScheduledTasks = allScheduledTasks },
            constraints);
        SolverDiagnostics.HotspotEnd(swP5FinalDiagnose, SolverDiagnostics.Hotspot.Phase5FinalDiagnose);
        SolveProgressReporter.Report("Phase5", "FinalDiagnose", 8, 10);

        // ── 2026-11-02｜**确定性指纹**（纯观测）：同一输入多轮跑出不同 `FinalTask` 条数 ─────────
        //   实测：同一份 PV 999329 输入、同一份代码连跑三轮，`FinalTask = 1,084,606 / 1,084,326 /
        //   1,085,066`，而未排侧（条数、量）逐位相同 ⇒ 差异在「排上的 Task 条数」，不满足「结果逐位相同」。
        //   只靠总数看不出是**哪条需求**变了，故此处按需求聚合出条数，算两个指纹：
        //     · `Count`      —— 条数之和（与 `FinalTask` 同值，便于对表）；
        //     · `XorDigest`  —— 逐需求 `hash(需求键, 条数, 计划量)` 的**异或**（与顺序无关，
        //                       两轮不同 ⇒ 必有不同的需求；两轮相同 ⇒ 至少这一层没变）。
        //   落成一条 `SolveTraceNote`（既有对外载体，Level=Info），**不新增 Core 字段、不改任何判定**。
        //   ⚠ **默认关闭**（开门：`APS_DETERMINISM_DIGEST=1`）。理由：`TraceNotes` 是**对外载体**
        //     （2号位 原样落 `APS_ETL_Log`），本条是内部排查口径，不该混进正常交付的追溯里；
        //     且既有单测会**按条数**断言 `TraceNotes`，默认注入会直接把它们打红（实测 2 条红）。
        if (Environment.GetEnvironmentVariable("APS_DETERMINISM_DIGEST") == "1")
        {
            var determinismNote = BuildDeterminismDigestNote(allScheduledTasks);
            if (determinismNote is not null) constraints.TraceNotes.Add(determinismNote);
        }
        // 2026-11-06 顾问复核（纯观测）：二次诊断之后到返回之间的**结果对象组装**（含 StageTiming 构建、
        //   确定性指纹、四个列表的投影）。CYL 是唯一反例 —— Phase5 残差 6 分 56 秒，而首次 Phase3 只有 5 秒
        //   ⇒ CYL 的残差不是二次诊断，446 万条 Task 的对象构造才是主嫌。本槽用来证实/否证。
        //   注意：只把 `return new …` 改成「先赋本地再返回」，**求值次序与内容一字未改**。
        var swP5ResultAsm = SolverDiagnostics.HotspotStart();

        // ── 2026-11-21（EX-T05；2号位 r14344 已在 `FinalTaskDraft` 加好字段）──
        //   **关键路径判定**：口径见 `CriticalPathCalculator` 类注释（纯时序 CPM：同需求按 OperationSeq 串联 +
        //   跨物料「子件末 Task → 父件首 Task（带 LagMinutes）」；基准 = 实测最晚 `PlannedEndTime`；
        //   `slack ≤ 1s ⇒ 关键`，负 slack 也判关键；成环返回空集，宁可不判也不给假 true/false）。
        //   ⚠ **只重建判为关键的少数 Task**：`IsCriticalPath` 默认即 `false`（=算过且不关键），
        //     非关键 Task 保持原引用 ⇒ 大域（CYL 数百万 Task）不会因此多复制一份全表。
        var criticalTaskIds = CriticalPathCalculator.Compute(allScheduledTasks, constraints.CrossMaterialLagMinutes);
        IReadOnlyList<FinalTaskDraft> finalTasksWithCriticalPath = criticalTaskIds.Count == 0
            ? allScheduledTasks
            : allScheduledTasks
                .Select(t => criticalTaskIds.Contains(t.FinalDraftId) ? WithCriticalPath(t, isCritical: true) : t)
                .ToList();

        // ── 2026-11-26（0号位《未排案例第二批》§9）：**归因闭合审计** ──
        //   0号位 逐字要求「需打印它实际走的分支标记」。实测 FRL **246 条**需求在账上
        //   「无 Task / 无 Timing / 无未排码」⇒ 既不算「排上」也不算「未排」，人工 PMC 无法追溯。
        //   本审计在结果装配**之前**扫一遍：凡「声明量 > 0 且 `FinalTasks` 里没有它的任何 Task
        //   且 `UnscheduledTasks` 里也没有它」的需求，一律留一条**决策说明层**注记，
        //   并附带「它到底走到了哪一步」的既有事实（批键是否形成 / 是否选过路 / 是否还有存活份额）。
        //   ⚠ **只留痕**：不改判定、不改任何数量、**不新增正式 ReasonCode**（冻结 15 码不动）。
        //   ⚠ r14490（2026-11-26，0号位 v1.13 复核两处改正）：
        //     ① **排除合法 `StageTiming` 载体** —— 末端/整条无 Routing Stage 的需求结构上就没有 Task，
        //        其时间由 `DemandCompletions[].StageTimings` 承载 ⇒ 不是「三无」。为此把
        //        `TimedStageTimingBuild` 提到审计**之前**求值，并把 `demandCompletions` 传进审计。
        //     ② **不再用 `AllocationSequence` 级份额求和断言「已合批落定」** —— 一个 seq 可含**多个需求**、
        //        且 `AllocationTaskShare` 跨 OP/Stage/切片，按 seq 求和后与**单个需求**净量比大小没有意义。
        //        改用 `landedQtyByDemand`（`BuildTerminalContributions` 的**需求级**落定量，唯一运行期真相）。
        var demandCompletionsForAudit = TimedStageTimingBuild(request, constraints, allScheduledTasks);
        AuditUnaccountedDemands(
            request, allScheduledTasks, unscheduledTasks, constraints,
            landedQtyByDemand, demandCompletionsForAudit);

        var finalResult = new DomainSolveResult
        {
            Success = !technicalFailure,
            ErrorMessage = composedErrorMessage,
            IsRoughCut = false,
            FinalTasks = finalTasksWithCriticalPath,
            AllocationShares = allocationShares,
            UnscheduledTasks = unscheduledTasks,
            PhysicalPeggingDrafts = taskDependencies,
            ExplanationFacts = finalDiagnostics.ExplanationFacts,
            // B.2：求解过程追溯（非排程结果）—— 由 Phase2/4 经 ConstraintContext.TraceNotes 收集，此处导出给 2号位 落库/透传
            SolveTraceNotes = constraints.TraceNotes,
            // ④⑤⑨（0号位 2026-09-29 裁决 §十四第 4/5/9 项）：末端/整条无 Routing Stage 的纯内存时间节点。
            // 载体在 Core（2号位 落），值由 1号位 填 —— 见 StageTimingNodeBuilder 类注释。
            // ⚠ 这些节点**不进 FinalTasks**：结构上就没有 Task 载体，不生成 TaskNo/MES工单。
            // r14490：复用审计前**已求值一次**的同一份结果（见上方 `demandCompletionsForAudit`）。
            //   ⚠ 行为差异仅一条：`StageTimingNodeBuilder.Build` 追加的追溯注记现在**先于**审计注记落位。
            //     集合内容、`CompletionTime` 取值、`CompletionTimeCertain` 三态均不变。
            DemandCompletions = demandCompletionsForAudit,
            Summary = new SolveSummary
            {
                TotalDrafts = allScheduledTasks.Count + unscheduledTasks.Count,
                ScheduledCount = allScheduledTasks.Count,
                UnscheduledCount = unscheduledTasks.Count,
                ElapsedMs = 0, // 由 FiniteCapacitySolver 填充
                IssueCount = finalDiagnostics.ExplanationFacts.Count,
                UsedRoughCut = false
            }
        };

        SolverDiagnostics.HotspotEnd(swP5ResultAsm, SolverDiagnostics.Hotspot.Phase5ResultAssembly);
        SolveProgressReporter.Report("Phase5", "Assembly", 10, 10);
        return finalResult;
    }

    /// <summary>
    /// 2026-11-06 顾问复核：`StageTimingNodeBuilder.Build` 的**计时包装**。
    ///   为什么不在调用点前后直接计时：该调用位于 `DomainSolveResult` 的**对象初始化器**里，
    ///   成员求值次序是语义的一部分 —— `SolveTraceNotes = constraints.TraceNotes` 写在它**之前**，
    ///   若把 `Build` 提到 `return` 之前求值，`Build` 追加的追溯会**改变** `SolveTraceNotes` 的内容。
    ///   故用包装保持原位求值，秩序与内容逐位不变。
    ///   纯观测；未开 scope 时 `HotspotStart()` 返回 0 ⇒ 零开销。
    /// </summary>
    private static List<DemandCompletionFact> TimedStageTimingBuild(
        DomainSolveRequest request,
        ConstraintContext constraints,
        IReadOnlyList<FinalTaskDraft> allScheduledTasks)
    {
        var sw = SolverDiagnostics.HotspotStart();
        try
        {
            return StageTimingNodeBuilder.Build(request, constraints, allScheduledTasks);
        }
        finally
        {
            SolverDiagnostics.HotspotEnd(sw, SolverDiagnostics.Hotspot.Phase5StageTimingBuild);
        }
    }

    /// <summary>
    /// §2.3（2026-10-12，2号位《技术事项汇总回执》§五 / §九#2）：把「Phase5 硬约束失败」/「技术失败」与
    /// 「Batch Policy 硬失败明细」拼成**带可解析前缀**的单串，交 `DomainSolveResult.ErrorMessage` 承载。
    ///
    /// 格式：`[Phase5] … | [Technical] … | [BatchPolicy] …`（按此顺序；缺项不出现；全空 ⇒ `null`）。
    ///   · **前缀稳定**是 2号位 的明确请求（其 §2.2：「我方建列时按你们 §2.3 的前缀拆列，请你们保持前缀稳定」）。
    ///   · `[BatchPolicy]` 段**有界**：只给「总数 + 分类计数 + 前 N 条示例（截断）」，**不把成千上万条明细
    ///     灌进单列** —— 2号位 全量 PV2 实测：21,787 条 C 桶需求中 **21,772 条**会被 PI 合法量门禁拦下
    ///     ⇒ 无界拼接会写出**兆字节级**字符串（该列日后要进 DDL 列，必须有界）。
    ///   · 明细正文取自分列表 <see cref="InitialScheduleResult.BatchPolicyConflicts"/> /
    ///     <see cref="InitialScheduleResult.BatchPolicyMissingDemandKeys"/> /
    ///     <see cref="InitialScheduleResult.BatchPolicyUnavailableDemandKeys"/>（元素前缀 = `[{LogicalDemandKey}] `）。
    /// </summary>
    /// <summary>
    /// 2026-11-26｜**归因闭合审计**（纯观测，不参与任何判定、不改任何数量）。
    ///
    /// <para><b>要解决的问题</b>（0号位《未排案例第二批》§9）：实测 FRL **246 条**需求在账上
    /// 「无 Task / 无 StageTimings / 无未排原因码」—— 既不算「排上」也不算「未排」，
    /// 结果里没有任何可追溯出口，人工 PMC 无法知道它为什么没做。
    /// 代表例 `999634_19165`（物料 365836，净量 1）：同物料同净量的兄弟需求 19141 / 46034 都排上了，
    /// 只有它三无。**隔离切片能排上**（3 Task），只有在 1,424 条同部门需求竞争时才变三无
    /// ⇒ 是全域竞争下某处把它「拿走了」却没留下任何痕迹。</para>
    ///
    /// <para><b>本方法做什么</b>：在结果装配前扫一遍需求，凡「声明量 &gt; 0 且
    /// `FinalTasks` 里没有它的 Task 且 `UnscheduledTasks` 里也没有它」的，留一条
    /// **决策说明层**注记（`P5_DEMAND_UNACCOUNTED`，**不是**正式 ReasonCode —— 冻结 15 码不动），
    /// 并把「它走到了哪一步」的既有事实一并带出，让下一次运行能直接定位分支。</para>
    ///
    /// <para><b>为什么是注记而不是改判定</b>：判「它算不算未排」会改变全域未排量，
    /// 属业务口径（0号位 裁）；本方法只负责让它**可被看见、可被计数**，绝不代裁。</para>
    /// </summary>
    private static void AuditUnaccountedDemands(
        DomainSolveRequest request,
        IReadOnlyList<FinalTaskDraft> tasks,
        IReadOnlyList<UnscheduledTaskResult> unscheduled,
        ConstraintContext constraints,
        IReadOnlyDictionary<string, decimal> landedQtyByDemand,
        IReadOnlyList<DemandCompletionFact> demandCompletions)
    {
        if (request.LogicalProductionDemands is not { Count: > 0 } demands) return;

        var scheduledKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in tasks)
        {
            if (!string.IsNullOrEmpty(t.SourceDraftId)) scheduledKeys.Add(t.SourceDraftId);
        }

        var unscheduledKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var u in unscheduled)
        {
            if (!string.IsNullOrEmpty(u.DraftId)) unscheduledKeys.Add(u.DraftId);
        }

        // ── 合法 `StageTiming` 载体（r14490，0号位 v1.13 复核第一项）──
        //   末端 Stage / 整条无 Routing Stage 的需求**结构上就没有 Task**（0号位 §9.2：禁止把无 Routing
        //   Stage 伪装成真实 Task）⇒ 它的完成时间由 `DemandCompletions[].StageTimings`（`NodeType=STAGE_TIMING`）
        //   承载。这种需求「无 Task」是**合法**的，不是「三无」，本审计必须排除，否则会把正常结构报成缺口。
        var timingKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in demandCompletions)
        {
            if (!string.IsNullOrEmpty(c.LogicalDemandKey) && c.StageTimings is { Count: > 0 })
            {
                timingKeys.Add(c.LogicalDemandKey);
            }
        }

        var emitted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in demands)
        {
            var key = d.LogicalDemandKey;
            if (string.IsNullOrEmpty(key)) continue;
            if (d.NetOutputQty <= 0m) continue;
            if (scheduledKeys.Contains(key)) continue;
            if (unscheduledKeys.Contains(key)) continue;
            if (timingKeys.Contains(key)) continue;   // 合法 StageTiming 载体 ⇒ 已记账

            SolverDiagnostics.CountPhase5UnaccountedDemand();
            if (!emitted.Add(key)) continue;

            var hasBatch = constraints.ExecutionBatchDraftKeys.TryGetValue(key, out var batchKeys)
                           && batchKeys is { Count: > 0 };
            var hasChosenRoute = constraints.ChosenRoutePaths.ContainsKey(key);

            // ── 需求级落定量（r14490，0号位 v1.13 复核第二项）──
            //   旧写法按 `AllocationSequence` 把**所有** `AllocationTaskShare.ComponentQty` 相加再与**单个需求**
            //   净量比大小。三处不成立：① 一个 `AllocationSequence` 可含**多个需求**（分母错）；
            //   ② 份额行是**末端 Task × Allocation** 粒度、可跨 OP/Stage/切片（分子重复计）；
            //   ③ 合批时同一份产出会被多个需求各记一次（分子再放大）。
            //   ⇒ 改取 `landedQtyByDemand` = `BuildTerminalContributions` 按 `DemandKey` 归集的落定量 ——
            //     那是「某需求在这批末端 Task 里究竟占多少」的唯一运行期真相，与份额分摊互不顶替。
            var landedQty = landedQtyByDemand.TryGetValue(key, out var lq) ? lq : 0m;
            var qtyText = d.NetOutputQty.ToString("G29", System.Globalization.CultureInfo.InvariantCulture);
            var landedText = landedQty.ToString("G29", System.Globalization.CultureInfo.InvariantCulture);

            // 三种结论（**同一现象、三种性质，不得混为一谈**）：
            //   · 落定量 ≥ 净量 ⇒ 它**已通过合批落定**（份额记在别人的末端 Task 上）⇒ 缺口在**账载体**；
            //   · 0 < 落定量 < 净量 ⇒ **部分落定**：一部分进了别人的 Task，剩余量既没排出也没登记未排；
            //   · 落定量 = 0 ⇒ **真归因缺口**，需逐分支查。
            var conclusion =
                landedQty >= d.NetOutputQty
                    ? "**账载体缺口（已合批落定）**：本需求在最终结果里没有自己的 Task，也未登记未排原因；"
                      + $"但末端 Task 构成里本需求**已落定 {landedText}** ≥ 净量 {qtyText}"
                      + " ⇒ **业务上已通过合批（份额并入其它需求的 Task）落定**，不是未排。"
                      + "缺口在于结果里**没有承载「本需求已排」这个事实的载体**"
                      + "（`FinalTasks` 按 `SourceDraftId` 归属，合批份额不产生自己的 Task）"
                      + "⇒ 下游按 taskCnt 统计会把「已排」读成「三无」。"
                    : landedQty > 0m
                        ? "**部分落定 + 归因缺口**：本需求在最终结果里没有自己的 Task、也未登记未排原因；"
                          + $"末端 Task 构成里本需求已落定 {landedText} < 净量 {qtyText}"
                          + $" ⇒ **剩余 {d.NetOutputQty - landedQty} 既没排出也没登记未排原因**，需逐分支查。"
                        : "**真归因缺口**：本需求在最终结果里既无任何 Task、也无 `StageTiming` 载体，"
                          + $"也未登记任何未排原因（需求级落定量 = {landedText}）"
                          + " ⇒ 账上既不算「已排」也不算「未排」。";

            constraints.TraceNotes.Add(new SolveTraceNote
            {
                Key = key,
                ReasonCode = "P5_DEMAND_UNACCOUNTED",
                Level = "Warning",
                Message = conclusion
                          + $"净量={qtyText}；需求级落定量={landedText}；物料={d.MaterialId}；"
                          + $"AllocationSequence={d.AllocationSequence}；StartStageCode={d.StartStageCode ?? "(null)"}；"
                          + $"执行批键形成={(hasBatch ? string.Join("/", batchKeys!) : "无")}；"
                          + $"选路登记={(hasChosenRoute ? "有" : "无")}。"
                          + "本码只作决策说明层留痕，**不是**正式 ReasonCode（冻结 15 码未扩展）；"
                          + "是否应计未排属业务口径，待 0号位 裁。"
            });
        }
    }

    /// <summary>
    /// 2026-11-02｜**确定性指纹**（纯观测，不参与任何判定）。
    ///
    /// 起因：同一输入、同一代码连跑三轮，`FinalTask` 得到 1,084,606 / 1,084,326 / 1,085,066，
    ///   而未排侧（条数、量）逐位相同 ⇒ 差异在「排上的 Task 条数」。只读总数看不出是哪条需求变了。
    ///
    /// 指纹设计（**与枚举顺序无关**，否则指纹自己就不确定）：
    ///   · `条数` = 全部 `${FinalDraftId}` 条数，与 `FinalTask` 同值，可直接对表；
    ///   · `Xor` = 逐条 (`FinalDraftId`, 需求量, 计划量) 三者字符串哈希的**异或** —— 异或可交换，
    ///     故与任务表顺序无关；两轮 `Xor` 不同 ⇒ 必有任务差异，相同 ⇒ 至少这一层没有差异。
    /// 用 <see cref="StringComparer.Ordinal"/> 的确定性哈希（`string.GetHashCode` 每进程随机，
    ///   **不能用**，否则跨进程必然对不上，会把确定性问题误报成「有差异」）。
    /// </summary>
    private static SolveTraceNote? BuildDeterminismDigestNote(IReadOnlyList<FinalTaskDraft> tasks)
    {
        if (tasks is null) return null;

        ulong xor = 0UL;
        foreach (var t in tasks)
        {
            ulong h = 1469598103934665603UL;   // FNV-1a 64 偏移基
            foreach (var ch in t.FinalDraftId ?? string.Empty) { h ^= ch; h *= 1099511628211UL; }
            h ^= (ulong)t.Quantity.GetHashCode();
            h *= 1099511628211UL;
            h ^= (ulong)t.PlannedProcessQty.GetHashCode();
            h *= 1099511628211UL;
            xor ^= h;
        }

        return new SolveTraceNote
        {
            Key = "(determinism)",
            ReasonCode = "SCHEDULE_DIGEST",
            Level = "Info",
            Message = $"确定性指纹：FinalTask={tasks.Count}，Xor=0x{xor:X16}"
                      + "（纯观测；两轮此值不同即说明排上的 Task 本身发生了变化）"
        };
    }

    internal static string? ComposeErrorMessage(
        string? phase5Segment,
        string? technicalSegment,
        InitialScheduleResult scheduleResult)
    {
        var segments = new List<string>();

        if (!string.IsNullOrWhiteSpace(phase5Segment))
        {
            segments.Add(phase5Segment!);
        }

        if (!string.IsNullOrWhiteSpace(technicalSegment))
        {
            segments.Add(technicalSegment!);
        }

        var hardFailures = scheduleResult.BatchPolicyHardFailures;
        if (hardFailures.Count > 0)
        {
            var missing = 0;
            var conflict = 0;
            var unavailable = 0;
            // ── 2026-11-24 D-04（0号位 §二「是否实证 B010 合法 PI Stage 上限及 Reason 关联」）──
            //   原 `else` 兜底把「一切非 MISSING/UNAVAILABLE」都算作 `conflict`。实测（FRL v5 / CYL v1 账本）：
            //     CYL 483 + FRL 59 = **542 条** `BATCH_POLICY_CONFLICT` 的明细文本全部以
            //     `PI_LEGAL_QTY_CONTRACT_PENDING` 开头 —— 真实原因是 **PI 法定量 / Stage 合法自由量缺失**，
            //     不是批次策略冲突；且按策略载体口径这些键全部是 `State=Valid`（载体根本没冲突）。
            //   冻结 ReasonCode 值域不变（出口码仍是既有那 15 个），仅把**聚合计数**按明细文本分列，
            //   使 0号位 能一眼看出「冲突」里有多少其实是 PI 契约待核。
            // ── 2026-11-29（0号位 主账 v1.20 §5 A2）──
            //   r14507 起 `BATCH_POLICY_MISSING` 里也有两条来源：① 真缺策略；② B-010 兜底条件成立
            //   但 **PI 权威事实未投影**（`B010_PI_QUANTITY_CONTRACT_PENDING`）。后者若并入 missing
            //   就会被读成「配置缺配」⇒ 先把这两组键分出来，聚合文本里单列（不改任何出口码/数量）。
            var piPendingKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in scheduleResult.BatchPolicyPiContractPendingDemandKeys)
            {
                if (entry.Length < 3 || entry[0] != '[') continue;
                var close = entry.IndexOf(']');
                if (close <= 1) continue;
                piPendingKeys.Add(entry.Substring(1, close - 1));
            }

            var piContractPending = 0;
            var piPendingInMissing = 0;
            foreach (var kv in hardFailures)
            {
                var reason = kv.Value;
                if (string.Equals(reason, "BATCH_POLICY_MISSING", StringComparison.Ordinal))
                {
                    missing++;
                    if (piPendingKeys.Contains(kv.Key)) piPendingInMissing++;
                }
                else if (string.Equals(reason, "BATCH_POLICY_STATE_UNAVAILABLE", StringComparison.Ordinal))
                {
                    // 2026-10-13：状态不可获得（输入契约缺陷）单独计数 —— 不并入 `conflict`，
                    //   否则「输入契约缺陷」会被读成「业务冲突」（0号位 §3.3 要求两类分列）。
                    unavailable++;
                }
                else
                {
                    // ── 2026-11-25（0号位 v1.5 请裁1 → A 方向）：PI 契约缺口**单列**，不计为 Batch 冲突 ──
                    //   逐字：「汇总必须单列、**不能计为实际 Batch 策略冲突**；用户业务解释不得冒称
                    //   Batch 配置冲突」「保留当前技术出口码兼容，不改冻结 15 码」。
                    //   ⇒ 逐需求出口码仍走 `BATCH_POLICY_CONFLICT`（值域不变、上层兼容），
                    //     但**本聚合计数**把它从 `conflict` 移出，单列到 `piContractPending`。
                    var detailText = FindBatchPolicyDetail(scheduleResult, kv.Key);
                    if (detailText is not null
                        && detailText.Contains("PI_LEGAL_QTY_CONTRACT_PENDING", StringComparison.Ordinal))
                    {
                        piContractPending++;
                    }
                    else
                    {
                        conflict++;
                    }
                }
            }

            const int sampleLimit = 3;
            const int sampleMaxChars = 200;
            var samples = new List<string>();
            foreach (var demandKey in hardFailures.Keys)
            {
                if (samples.Count >= sampleLimit)
                {
                    break;
                }

                var detail = FindBatchPolicyDetail(scheduleResult, demandKey);
                if (detail is null)
                {
                    continue;
                }

                samples.Add(detail.Length > sampleMaxChars
                    ? detail.Substring(0, sampleMaxChars) + "…"
                    : detail);
            }

            var text = $"[BatchPolicy] 硬失败需求 {hardFailures.Count} 条"
                     + $"（BATCH_POLICY_MISSING {missing}"
                     + (piPendingInMissing > 0
                         ? $"〔其中 PI 契约待核 {piPendingInMissing}：B010 兜底前置事实缺失，"
                           + "非 Batch 配置缺配〕"
                         : string.Empty)
                     + $" / BATCH_POLICY_CONFLICT {conflict}"
                     + (piContractPending > 0
                         ? $"〔其中 PI 契约待核 {piContractPending}：明细为 PI_LEGAL_QTY_CONTRACT_PENDING，"
                           + "非批次策略冲突〕"
                         : string.Empty)
                     + $" / BATCH_POLICY_STATE_UNAVAILABLE {unavailable}）";
            if (samples.Count > 0)
            {
                text += "；示例：" + string.Join(" ; ", samples);
            }

            segments.Add(text);
        }

        return segments.Count == 0 ? null : string.Join(" | ", segments);
    }

    /// <summary>
    /// 按需求键在 Batch Policy 分列表里取回**人可读明细**（元素形如 `[{LogicalDemandKey}] {ConflictReason}`）。
    /// 找不到 ⇒ `null`（不伪造）。
    /// </summary>
    internal static string? FindBatchPolicyDetail(InitialScheduleResult scheduleResult, string logicalDemandKey)
    {
        var prefix = $"[{logicalDemandKey}] ";

        foreach (var entry in scheduleResult.BatchPolicyConflicts)
        {
            if (entry.StartsWith(prefix, StringComparison.Ordinal))
            {
                return entry;
            }
        }

        foreach (var entry in scheduleResult.BatchPolicyMissingDemandKeys)
        {
            if (entry.StartsWith(prefix, StringComparison.Ordinal))
            {
                return entry;
            }
        }

        // 2026-10-13：第三类 —— 状态不可获得（输入契约缺陷）。
        foreach (var entry in scheduleResult.BatchPolicyUnavailableDemandKeys)
        {
            if (entry.StartsWith(prefix, StringComparison.Ordinal))
            {
                return entry;
            }
        }

        // 2026-11-29：第四类 —— PI 合法量契约待核（r14507 单列）。
        //   该列的需求**不再**出现在前两张分列表里 ⇒ 不查这里，调用方（聚合计数 / 未排明细 / 示例）
        //   会一律取不到明细，把「PI 事实未证」误判成「无明细的 Batch 冲突」。
        foreach (var entry in scheduleResult.BatchPolicyPiContractPendingDemandKeys)
        {
            if (entry.StartsWith(prefix, StringComparison.Ordinal))
            {
                return entry;
            }
        }

        return null;
    }

    /// <summary>
    /// 2026-10-20 二十六刀：按 `LogicalDemandKey` 取需求（索引优先、原线性查找兜底）。
    ///   `key` 为 null 或索引未命中 ⇒ 回落原 `FirstOrDefault`，与改前**逐字等价**。
    ///   三张根因判定（缺部门 / StageSeq 冲突 / 日历覆盖不足）原本各扫一遍全表，现在共用一个索引。
    /// </summary>
    private static LogicalProductionDemand? FindDemandByLogicalKey(
        DomainSolveRequest request,
        Dictionary<string, LogicalProductionDemand> demandByLogicalKey,
        string? key)
        => key is not null && demandByLogicalKey.TryGetValue(key, out var indexed)
            ? indexed
            : request.LogicalProductionDemands.FirstOrDefault(d => d.LogicalDemandKey == key);

    /// <summary>
    /// 判断某 Demand 是否因缺失生产部门 Context 而被排除（最小B）。
    /// 部门锁定在 Phase 1 完成，缺失 Context 的 Material 记入 constraints.MissingDepartmentContextMaterialIds；
    /// 此处按 LogicalDemandKey → MaterialId 反查，给 Unscheduled 结果补正确的 Reason。
    /// </summary>
    /// <summary>
    /// 2026-11-03｜`MISSING_PRODUCTION_DEPARTMENT_CONTEXT` 的**人可读明细**（纯文案，不改判定）。
    ///
    /// 起因：该出口此前只给泛化 Reason、不给明细 ⇒ 未排逐条 CSV 里 2,143 行全是「无明细」，
    ///   数据方拿到只有 `DraftId`，无法定位「要补 `MaterialStageDeptContext` 的哪一行」。
    ///
    /// 输出三件（全部取自本次求解的内存事实，不查库）：
    ///   ① 物料号；② 本次求解范围内**缺部门上下文的 Stage 列表**；③ 该物料在本次输入里**现有的部门行**。
    /// 若 ③ 为空 ⇒ 该物料一条部门行都没有，只能整条补；若 ③ 有值但不含 ① 的 Stage ⇒ 只补缺的那个 Stage。
    /// </summary>
    internal static string BuildMissingDepartmentDetail(
        string demandKey,
        Dictionary<string, LogicalProductionDemand> demandByLogicalKey,
        DomainSolveRequest request,
        ConstraintContext constraints)
    {
        var demand = FindDemandByLogicalKey(request, demandByLogicalKey, demandKey);
        if (demand is null)
        {
            return "缺生产部门上下文（未能在请求中回查到该需求的物料信息）。";
        }

        var materialId = demand.MaterialId;

        var missStages = constraints.MissingDepartmentContextStages.TryGetValue(materialId, out var stages)
                         && stages.Count > 0
            ? string.Join("/", stages)
            : "(未登记到具体 Stage)";

        var existingDepts = (request.MaterialStageDepartmentContexts ?? Array.Empty<MaterialStageDepartmentContextDto>())
            .Where(c => c.MaterialId == materialId)
            .Select(c => c.ProductionDepartmentId)
            .Distinct()
            .OrderBy(d => d)
            .ToList();

        var deptsDesc = existingDepts.Count == 0
            ? "该物料在本次输入里**一条部门上下文行都没有** ⇒ 需整条补 `MaterialStageDeptContext`"
            : $"该物料现有部门行 = {string.Join("/", existingDepts)}（但不含上述 Stage）";

        return $"缺生产部门上下文：物料 {materialId}，需求起点 Stage='{demand.StartStageCode}'；"
               + $"本次求解范围内**缺部门上下文的 Stage = {missStages}**；{deptsDesc}。"
               + "⇒ 需求不进 Phase2 排程，按业务未排计入 U。";
    }

    private bool IsMissingDepartmentContext(
        string demandKey,
        Dictionary<string, LogicalProductionDemand> demandByLogicalKey,
        DomainSolveRequest request,
        ConstraintContext constraints)
    {
        var demand = FindDemandByLogicalKey(request, demandByLogicalKey, demandKey);
        if (demand == null)
        {
            return false;
        }
        // MSDC Stage 级隔离（裁决 v1.2 §4）：改**需求级**归因——只有必要链穿过缺/冲突 MSDC Stage 的需求
        //   才记缺部门；同物料独立完整合法链需求不连坐（不再按 MaterialId 整物料归因）。Reason 字面值不变。
        return constraints.MissingDepartmentContextDemandKeys.Contains(demandKey);
    }

    /// <summary>
    /// 判断某 Demand 是否因 StageSeq 全序冲突而被拒绝出计划（B-1，0号位 2026-09-29 裁决 §2.3）。
    /// 冲突在 Phase 1 <c>ValidateStageSequences</c> 登记（按 MaterialId），此处按
    /// LogicalDemandKey → MaterialId 反查，给 Unscheduled 结果补 Reason = STAGE_SEQUENCE_CONFLICT。
    /// </summary>
    private bool IsStageSequenceConflict(
        string demandKey,
        Dictionary<string, LogicalProductionDemand> demandByLogicalKey,
        DomainSolveRequest request,
        ConstraintContext constraints)
    {
        var demand = FindDemandByLogicalKey(request, demandByLogicalKey, demandKey);
        if (demand == null)
        {
            return false;
        }
        return constraints.StageSequenceConflictMaterialIds.Contains(demand.MaterialId);
    }

    /// <summary>
    /// 判断某 Demand 是否因「真实资源日历覆盖不足」而排不下（C-1，0号位 2026-09-28 裁决 §11.3）。
    ///
    /// 裁定原文（`0号位代码审核意见/20260928/APS_V1_批量正倒排执行批_0号位对1_2_3号位评估回执统一解读与裁决回复_v1.0_20260928.md:509-533`）：
    ///   「如果直到正式 Calendar 末端仍找不到：返回 `CALENDAR_COVERAGE_INSUFFICIENT` 或现有等价 Issue。
    ///     其业务含义是：**日历覆盖范围不足，APS 无法证明更远未来的合法产能**。
    ///     这**不是**『真实产能一定不存在』，也**不是**『普通延期』。」
    /// 同裁决 §11.1 已明确 PlanningEnd 不是硬终止边界（正排只受日历窗 `calWindow.End` 约束，见
    /// `PhaseTwoInitialScheduler.FindForwardSlot`）；§11.2 禁止制造虚拟 7×24 日历 / 低置信虚拟 Capacity Slot
    /// 作为正式计划 ⇒ 本判据**只**看真实 <see cref="ConstraintContext.ResourceCalendars"/>
    /// （Phase1 `BuildResourceCalendars` 仅装载 `IsAvailable` 窗），不引入任何合成产能。
    ///
    /// 【判据 —— 2026-10-07 按 0号位 P1-04 整改为**逐工序**】该 Demand 的**每一个**必须执行的
    ///   `FINITE_RESOURCE` 工序，都存在「其合法资格资源 × 该资源真实日历窗」能容纳**该工序**时长。
    ///   · **旧实现的 Bug**（0号位 2026-10-07 审核 P1-04）：原判据为「**任一**工序能塞进**任一**窗」
    ///     即返回覆盖足够（`durations.Any(d =&gt; d &lt;= windowMinutes)`）。多工序需求下会**漏判** ——
    ///     例：OP10=30min 塞得进 60min 窗、OP20=180min 永远塞不进，旧码因 OP10 通过而判「覆盖足够」，
    ///     但 OP20 实无合法日历窗 ⇒ 该 Demand 仍会因日历覆盖不足排不下。三条旧单测**全是单工序**，故未暴露。
    ///   · 工序身份用 **(ProductionDepartmentId, OperationCode)**：与 <c>EligibilityLookupKey</c> 的部门维度同口径，
    ///     消解「同物料同工序码跨部门」的歧义（2号位 实测 117 物料）。
    ///   · 只取 `FINITE_RESOURCE` 工序：`UNCONSTRAINED` / `WAIT_ONLY` 不占正式资源日历
    ///     （Phase2 对二者跳过资源找槽、Task `ResourceId=NULL`），纳入会误报。
    ///   · 与 Phase2 <c>FindForwardSlot</c> 同源：该方法对「该资源无日历」与「窗长装不下」**均**返回 null ⇒ 需求 Unscheduled。
    ///   · 保守性：任一工序在任一资格资源的任一窗装下即视为该工序可排；**不抢**缺部门 / StageSeq 冲突 / 其它根因的归属。
    /// </summary>
    private bool IsCalendarCoverageInsufficient(
        string demandKey,
        Dictionary<string, LogicalProductionDemand> demandByLogicalKey,
        DomainSolveRequest request,
        ConstraintContext constraints,
        Dictionary<(int MaterialId, RoutePathKey Path), List<LPS.APS.Core.Entities.APS.RoutingOperation>> routingOpsByMaterialRoutePath,
        out string? detail)
    {
        // 2026-10-22（2号位 回执 §四）：本判定**同时**产出人可读诊断正文，
        //   经 `SolveTraceNotes` 送给 2号位 —— 他们那边 `ScheduleExplanationFact.ResourceId` 全为 NULL，
        //   只有「覆盖不足」这个结论定不到资源。正文只用于定位，**不参与任何判定**。
        detail = null;

        var demand = FindDemandByLogicalKey(request, demandByLogicalKey, demandKey);
        if (demand == null)
        {
            return false;
        }

        // P1-04（0号位 2026-10-07 裁决 §3.4）**Path 隔离**：判据必须**只对该需求已选中的 Path** 判 ——
        //   未选中 Path 的工序混入会过度误报（另一条备选路径的长工序与本需求无关）。
        //   选中路径 = Phase2 登记 → 需求固定路径 → 唯一那条；多路径且未登记 ⇒ 不抢日历归属。
        if (!constraints.TryGetDemandRoutePath(
                demandKey, demand.MaterialId, demand.RouteCode, demand.PathId, out var chosenPath))
        {
            return false;
        }

        // 该物料的**逐工序**时长（含 Setup，与 Phase2 占资源窗口径一致），**限定选中 Path**。
        // 时长源仍取 RoutingOperation（OperationNode 已按 item1 删除静态 SetupTime 字段）。
        long swCalScan = SolverDiagnostics.HotspotStart();
        // 2026-10-28：桶由调用方一次建好（键 = `(MaterialId, RouteCode, PathId)`），桶内再按原谓词过滤。
        //   三元组与原谓词一一对应：`op.MaterialId == demand.MaterialId`、`op.RouteCode` 序数相等、`op.PathId` 相等
        //   ⇒ 「全表扫 + 三谓词」与「按三元组直取桶 + 零谓词」选出的是同一批行，逐元素等价。
        //   桶里没有行 ⇒ 原实现筛完也是空 `operations` ⇒ 同样 `return false`。
        if (!routingOpsByMaterialRoutePath.TryGetValue(
                (demand.MaterialId, chosenPath), out var candidateOps))
        {
            SolverDiagnostics.HotspotEnd(swCalScan, SolverDiagnostics.Hotspot.Phase5CalendarScan);
            return false;   // 该物料/路径下无任何工序行 ⇒ 无有限资源工序 ⇒ 根因不是日历
        }

        var operations = candidateOps
            .Where(op => string.Equals(op.OperationPlanningMode, "FINITE_RESOURCE", StringComparison.Ordinal))
            .GroupBy(op => (op.ProductionDepartmentId, op.OperationCode))
            .Select(g => (
                DepartmentId: g.Key.ProductionDepartmentId,
                OperationCode: g.Key.OperationCode,
                // ── 2026-10-28｜R04-S-G-Units 的**绕过入口**处（0号位 要求自查「有没有绕过装配点的原始字段调用」）──
                //   这里的 `op` 是**原始** `RoutingOperation`（不是装配后的 `OperationNode`）⇒ `StandardDuration`
                //   仍是源事实**秒**，必须在本处自己 ÷60。原来不除 ⇒ 拿「秒」去比「分钟」的日历窗长
                //   （下一段 `windows.Any(w => (w.End - w.Start).TotalMinutes >= op.DurationMinutes)`）
                //   恒判装不下 ⇒ CALENDAR_COVERAGE_INSUFFICIENT **误报**。这是全仓唯一一处绕过装配点的读取：
                //   其余 8 处（Phase2 `:3792/:4058/:4405/:4699/:8493`、Phase4 `:1187/:1725`、
                //   `SchedulingDirectionResolver:252`）读的都是 `OperationNode.StandardDuration`，已由装配点统一转换。
                //   ⚠ `op.SetupTime` **不除**：冻结 DDL v5.1.2 定「换型时间，单位：分钟」。
                //     （顺带修掉原式「秒 + 分钟」的单位混加。）
                DurationMinutes: g.Max(op => (double)(op.StandardDuration / 60m + op.SetupTime))))
            .ToList();
        SolverDiagnostics.HotspotEnd(swCalScan, SolverDiagnostics.Hotspot.Phase5CalendarScan);
        if (operations.Count == 0)
        {
            return false;   // 无有限资源工序 ⇒ 根因不是日历
        }

        // 逐工序校验：**每个**有限资源工序都必须 ∃「其资格资源 × 其真实日历窗」装得下。
        foreach (var op in operations)
        {
            // 该工序有资格的全部资源（按 MaterialId + 部门 + RouteCode + PathId + 工序码归集，
            // 与 EligibilityLookupKey 口径一致 —— P1-04 Path 隔离：不得跨 Path 混用资格）
            // 2026-10-28：原实现把资格字典**当列表扫**（成本 = 未排程需求数 × 工序数 × 资格键数）。
            //   这张字典的键就是 `EligibilityLookupKey(MaterialId, ProductionDepartmentId, RouteCode, PathId, OperationCode)`，
            //   与上面五个谓词**一一对应**。判等口径也相同：`EligibilityLookupKey` 是 `readonly record struct`，
            //   生成的 `Equals` 对 string 成员走 `EqualityComparer<string>.Default`（= 序数比较），
            //   而原谓词显式写的就是 `StringComparison.Ordinal`
            //   ⇒ 「扫一遍取相等项」与「按同一个键直取」选出的条目完全相同，逐元素等价。
            var eligibleResourceIds = new List<int>();
            if (constraints.OperationResourceEligibility.TryGetValue(
                    new EligibilityLookupKey(
                        demand.MaterialId, op.DepartmentId, chosenPath.RouteCode, chosenPath.PathId, op.OperationCode),
                    out var eligibleForOp))
            {
                // `Distinct` 保留：字典值是该键聚合出的 ResourceId 列表，组内仍可能重复。
                eligibleResourceIds = eligibleForOp.Distinct().ToList();
            }
            if (eligibleResourceIds.Count == 0)
            {
                return false;   // 无资格资源 ⇒ 根因是工艺/资格，不是日历（保守：不抢归属）
            }

            var anyWindowFits = false;
            // 诊断用（只在**判失败**时读）：把「为什么装不下」拆成两档 ——
            //   ① 该资源**根本没有日历行**（缺行／上级缺配）② 有行但**没有任何窗装得下**（窗长不足／窗不在需求日期段）。
            //   2号位 实测 43/43 候选资源都有日历行、全库无 OFF ⇒ 若 ① 恒 0、② 恒 N ⇒ 问题在窗长或日期段，不在缺行。
            var noCalendarRows = 0;
            var hasRowsNoFit = 0;
            var firstResourceId = eligibleResourceIds[0];
            long firstResourceRowCount = 0;
            double firstResourceLongestWindow = 0d;
            foreach (var resourceId in eligibleResourceIds)
            {
                if (!constraints.ResourceCalendars.TryGetValue(resourceId, out var windows) || windows.Count == 0)
                {
                    noCalendarRows++;
                    continue;
                }

                hasRowsNoFit++;
                if (resourceId == firstResourceId)
                {
                    firstResourceRowCount = windows.Count;
                    firstResourceLongestWindow = windows.Max(w => (w.End - w.Start).TotalMinutes);
                }

                if (windows.Any(w => (w.End - w.Start).TotalMinutes >= op.DurationMinutes))
                {
                    anyWindowFits = true;
                    break;
                }
            }

            if (!anyWindowFits)
            {
                // 该工序在**所有**资格资源的真实日历中均装不下 ⇒ 日历覆盖不足（按 §11.2 判）
                // ── 2026-11-03 措辞订正（2号位 《未排12509片成因回执》§3.2 指出）──
                //   原文案写「日历行 0 条」，会被读成「**库里**没有日历数据」——**不准确**。
                //   本判据读的是 `constraints.ResourceCalendars`，即**本次载荷内解析后**的可用窗，不是库表。
                //   （装载：`SchedulingOrchestrator.cs:1689` 全表无 WHERE 读 `ResourceCalendarSlot`
                //     → 三级继承解析 → `PeggingOrchestrator.cs:811 BuildResourceCalendarSlots`。）
                //   ⇒ 改说「载荷内可用窗」，并明写「成因可能是原始缺行、也可能是设备状态不可用」，
                //     不替装载侧猜是哪一种 —— 载荷 `ResourceDefinition` 无状态字段，1号位 看不到 MC/DC。
                detail = $"工序 {op.OperationCode}（生产部门 {op.DepartmentId}）时长 {op.DurationMinutes:0.##} 分钟："
                       + $"选中路径 RouteCode={chosenPath.RouteCode} / PathId={chosenPath.PathId}；"
                       + $"有资格资源 {eligibleResourceIds.Count} 个（首个 ResourceId={firstResourceId}），"
                       + $"其中【本次载荷内无可用窗】{noCalendarRows} 个、【有窗但无一装得下】{hasRowsNoFit} 个；"
                       + $"首个 ResourceId={firstResourceId} 的可用窗 {firstResourceRowCount} 个，最长窗 {firstResourceLongestWindow:0.##} 分钟。"
                       + "⇒ 本判据只分两档：该资源在**本次载荷内**没有可用窗 / 有窗但所有窗都短于工艺时长。"
                       + "⚠「载荷内无窗」的成因可能是原始日历缺行，也可能是设备状态不可用（载荷 `ResourceDefinition` 不带状态，"
                       + "本处**不区分成因**，只报载荷事实）。"
                       + "（日期段与工厂部门关联**不在**本判据内 —— 日历装载不做日期裁剪，资格侧已按部门归集。）";
                return true;
            }
        }

        // 所有有限资源工序都至少有一个可容纳窗 ⇒ 覆盖足够（保守返回 false）
        return false;
    }

    /// <summary>
    /// P1 整改（0号位 2026-10-09《未命名的Markdown文件 (3)(1).md》§一 第 3 行）：本需求是否**按 FORWARD 处理**。
    ///
    /// 判据 = Phase2 登记于 <see cref="ConstraintContext.ResolvedDirections"/> 的**本需求自决方向**，
    ///   **不是** Run 级原始策略值 —— 整改前 Phase5 直接比较 `SchedulingDirection == "FORWARD"`，
    ///   Run 级为 `AUTO` 时恒为 false ⇒ 即使本需求自决为 FORWARD 也永不进入压实 / 序列优化。
    ///
    /// 零回归：Run 级 `FORWARD`/`BACKWARD` ⇒ Phase2 登记的即原值 ⇒ 本判据与整改前**逐字等价**。
    /// 未登记（旁路 / 早期 `continue` 的需求）⇒ 回落 Run 级原值（保守，与整改前一致）。
    /// </summary>
    private static bool IsForwardDemand(string demandKey, DomainSolveRequest request, ConstraintContext constraints)
    {
        if (constraints.ResolvedDirections.TryGetValue(demandKey, out var resolved))
        {
            return string.Equals(resolved, "FORWARD", StringComparison.Ordinal);
        }

        return string.Equals(
            request.StrategySnapshot.Parameters.SchedulingDirection, "FORWARD", StringComparison.Ordinal);
    }

    /// <summary>
    /// NEW-P1-01（0号位 2026-10-09《APS_V1_3_20261009.md》§三 / §六.2）：本 **Task** 是否**按 FORWARD 处理**。
    ///
    /// 复审判词：「`RunBatchPlan` 循环结束仅返回**一个** `Direction`（= 最后一个落定Batch的方向），
    ///   不能代表前面的Batch」；「Phase5 `IsForwardDemand()` 仅按**需求Key**读取方向」⇒ 同一需求多批不同方向时
    ///   Phase5 会用**错批的方向**决定**所有** Task 的可移动性（应保护的 JIT 片段可能被前推 / Setup 重排）。
    ///
    /// 消费身份**优先 `ExecutionBatchDraftKey`**（冻结模型：**每个执行批独立**做 Direction + Routing +
    ///   Resource + Calendar + Setup 联合求解 ⇒ 方向是**批级**属性）；消费顺序：
    ///     ① <c>task.ExecutionBatchDraftKey</c> 命中 <see cref="ConstraintContext.ResolvedBatchDirections"/> ⇒ 用该值；
    ///     ② 回落到需求级 <see cref="ConstraintContext.ResolvedDirections"/>（= 既有 <see cref="IsForwardDemand"/> 口径）；
    ///     ③ 再回落 Run 级原始策略值。
    ///
    /// 零回归：单批需求 ⇒ 批键方向 == 需求级方向 ⇒ 与整改前**逐字等价**；
    ///   `ExecutionBatchDraftKey == null`（V1 常态旁路 / 未归批 Task）⇒ 直接走 ②③，与整改前完全一致。
    /// </summary>
    private static bool IsForwardTask(FinalTaskDraft task, DomainSolveRequest request, ConstraintContext constraints)
    {
        if (!string.IsNullOrEmpty(task.ExecutionBatchDraftKey)
            && constraints.ResolvedBatchDirections.TryGetValue(task.ExecutionBatchDraftKey!, out var batchDirection))
        {
            return string.Equals(batchDirection, "FORWARD", StringComparison.Ordinal);
        }

        return IsForwardDemand(task.SourceDraftId, request, constraints);
    }

    /// <summary>
    /// P1-05：Gap Compaction —— 保序前向压实（V1 最小实现，Level 3 次级优化）。
    /// 仅 FORWARD 方向执行；把 Task 拉进更早的日历可用空档，全程满足：
    /// - Level 0 硬约束：Calendar/占用含 Setup（复用 Phase4.FindForwardSlot 唯一实现）/不换资源（Eligibility 不变）/
    ///   Routing 依赖含 Lag（Split 多前序取最大）/物料多段 Quantity-Time/跨物料子件完成（块4）/
    ///   Execution-Firm-Frozen 不可移动（复用 Phase4.IdentifyImmovableTasks）/ExternalDomain 阻挡（BuildResourceOccupancy 已含）；
    /// - Level 1/2：只提前、不推迟 → Demand 履约与交期不可能恶化；
    /// - 稳定性：仅严格增益（新加工开始 &lt; 旧加工开始）才移动；同资源前序占用末端/后继占用起点作序界，绝不重排序；
    /// - 避免过早生产：floor 含物料可用时间与全部依赖下界；BACKWARD/MIXED JIT 锚点整体跳过不前拉。
    /// Setup 减少：保序压实不改变资源上的产品先后关系（FromMaterial 链不变），Setup 不恶化；
    /// 真正的 Setup 序列优化属 item1 夜间 FULL 有界搜索（待 2号位 规则通道接线）。
    /// </summary>
    /// <summary>
    /// **Phase5 入口快照**（调试专用，`APS_PHASE5_SNAPSHOT_DIR` 未设 ⇒ 零开销直接返回）。
    ///
    /// 用户 2026-10-28 要求：「跑过的数据没必要从头再来，保留一下之前进 Phase5 的数据直接测就行」。
    /// 全量一轮 71 分钟，其中 Phase1+Phase2+Phase4 约 43 分钟只是在**生产 Phase5 的入参**；
    /// 落盘后 Phase5 可离线重放（不连库、不重跑 Phase2，且可按需求切片到秒级）。
    ///
    /// 落两份：
    ///   · `request.json` —— Phase1 原始入参，重放侧据此用 `PhaseOneConstraintBuilder` 重建 `ConstraintContext`
    ///     （Phase1 实测 3.6 秒，不必序列化 30 多个内部类型的上下文）。
    ///   · `tasks.json` —— Phase4 结束后的**全部**已排 Task ＝ `CompactGaps` 的真实入参。
    ///
    /// ⚠ 「Scheduling 纯内存零 I/O」这条**只在本环境变量显式设置时失效**；默认路径一字不写盘。
    /// ⚠ 必须**流式**写盘：PV190 量级下 `JsonSerializer.Serialize(object)` 会先拼成数百 MB 的 string（LOH）。
    /// </summary>
    private static void SnapshotPhase5Inputs(
        List<FinalTaskDraft> tasks,
        DomainSolveRequest request,
        ConstraintContext constraints,
        InitialScheduleResult schedule,
        RepairResult repair)
        => SnapshotPhase5InputsTo(
            Environment.GetEnvironmentVariable("APS_PHASE5_SNAPSHOT_DIR"),
            tasks, request, constraints, schedule, repair);

    /// <summary>仅供测试：显式目录版（避免进程级环境变量在并行测试中互串）。</summary>
    internal static void SnapshotPhase5InputsForTest(
        string? dir,
        List<FinalTaskDraft> tasks,
        DomainSolveRequest request,
        ConstraintContext constraints,
        InitialScheduleResult? schedule = null,
        RepairResult? repair = null)
        => SnapshotPhase5InputsTo(dir, tasks, request, constraints, schedule, repair);

    private static void SnapshotPhase5InputsTo(
        string? dir,
        List<FinalTaskDraft> tasks,
        DomainSolveRequest request,
        ConstraintContext constraints,
        InitialScheduleResult? schedule,
        RepairResult? repair)
    {
        if (string.IsNullOrWhiteSpace(dir))
        {
            return;
        }

        System.IO.Directory.CreateDirectory(dir);

        var options = new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = false,
            NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals
        };

        using (var fs = new System.IO.FileStream(
                   System.IO.Path.Combine(dir, "request.json"),
                   System.IO.FileMode.Create, System.IO.FileAccess.Write,
                   System.IO.FileShare.Read, bufferSize: 1 << 20))
        {
            System.Text.Json.JsonSerializer.Serialize(fs, request, options);
        }

        using (var fs = new System.IO.FileStream(
                   System.IO.Path.Combine(dir, "tasks.json"),
                   System.IO.FileMode.Create, System.IO.FileAccess.Write,
                   System.IO.FileShare.Read, bufferSize: 1 << 20))
        {
            System.Text.Json.JsonSerializer.Serialize(fs, tasks, options);
        }

        // ── `context.json`：**Phase2/Phase4 运行期登记**的那几张表 ──
        //   `request` 重建不出它们（`PhaseOneConstraintBuilder` 只在 Phase1 跑，这六张表是后写的），
        //   而 Phase5 的门控（`IsForwardDemand`/`IsForwardTask`）、取图链（`TryGetGraphForBatch`
        //   → `TryGetBatchRoutingGraph`/`TryGetDemandRoutingGraph`）都读它们。
        //   漏了 ⇒ 重放口径与生产不一致，结论不可信（2026-10-28 首轮重放已踩：越序边两侧源需求不同，
        //   但无法判断是生产真实存在还是重放自造）。
        var contextSnapshot = new Phase5ContextSnapshot();
        foreach (var kv in constraints.ResolvedDirections)
            contextSnapshot.ResolvedDirections[kv.Key] = kv.Value;
        foreach (var kv in constraints.ResolvedBatchDirections)
            contextSnapshot.ResolvedBatchDirections[kv.Key] = kv.Value;
        foreach (var kv in constraints.ChosenRoutePaths)
            contextSnapshot.ChosenRoutePaths[kv.Key] = kv.Value.ToString();
        foreach (var kv in constraints.ChosenBatchRoutePaths)
            contextSnapshot.ChosenBatchRoutePaths[kv.Key] = kv.Value.ToString();
        foreach (var kv in constraints.ExecutionBatchDraftKeys)
            contextSnapshot.ExecutionBatchDraftKeys[kv.Key] = new List<string>(kv.Value);
        foreach (var kv in constraints.ExecutionBatchPlans)
        {
            var entries = new List<Phase5BatchPlanEntry>(kv.Value.Count);
            foreach (var entry in kv.Value)
            {
                entries.Add(new Phase5BatchPlanEntry
                {
                    BatchKey = entry.BatchKey,
                    NetOutputQty = entry.NetOutputQty,
                    PlannedProcessQty = entry.PlannedProcessQty
                });
            }

            contextSnapshot.ExecutionBatchPlans[kv.Key] = entries;
        }

        // 2026-11-20：原始净量映射（Phase2 登记，Phase1 无法重建）⇒ 必须随快照落盘，
        //   否则 Phase5-only 重放会退回旧锚点（实测 999507 旧快照：ΣShare 478 > Quantity 41）。
        foreach (var kv in constraints.RawBatchNetByExecutionBatchKey)
            contextSnapshot.RawBatchNetByExecutionBatchKey[kv.Key] = kv.Value;

        // 0号位 v2.32：四本账必须随快照 —— 否则重放侧为空、与连续运行对不上（本用例已实测）。
        foreach (var kv in constraints.SharedSupplyCommittedByEdge)
            contextSnapshot.CommittedByEdge.Add(new Phase5LedgerRow
            { Key1 = kv.Key.Parent, Key2 = kv.Key.Child, Qty = kv.Value });
        foreach (var kv in constraints.SharedSupplyConsumedQty)
            contextSnapshot.ConsumedQty.Add(new Phase5LedgerRow { Key1 = kv.Key, Qty = kv.Value });
        foreach (var kv in constraints.SharedSupplyConsumedBySource)
            contextSnapshot.ConsumedBySource.Add(new Phase5LedgerRow
            { Key1 = kv.Key.ChildKey, Key2 = kv.Key.SourceId, Qty = kv.Value });
        foreach (var kv in constraints.SharedSupplyCommittedByParentSource)
            contextSnapshot.CommittedByParentSource.Add(new Phase5LedgerRow
            { Key1 = kv.Key.Parent, Key2 = kv.Key.Child, Key3 = kv.Key.SourceId, Qty = kv.Value });

        // P2 结果侧（P5 直接消费；缺它重放 U 会归零）
        if (schedule is not null)
        {
            contextSnapshot.UnscheduledDemandKeys.AddRange(schedule.UnscheduledDemandKeys);
            foreach (var kv in schedule.PiLegalQuantityCapped)
                contextSnapshot.PiLegalQuantityCapped[kv.Key] = kv.Value;
            foreach (var kv in schedule.PiLegalQuantityBlocked)
                contextSnapshot.PiLegalQuantityBlocked[kv.Key] = kv.Value;
            foreach (var kv in schedule.AllocationTaskShare)
            {
                contextSnapshot.AllocationTaskShare[kv.Key] = kv.Value
                    .Select(x => new Phase5ShareRow { DemandKey = x.DemandKey, ShareQty = x.ShareQty })
                    .ToList();
            }
        }
        if (repair is not null)
        {
            foreach (var k in repair.StillUnscheduledKeys)
            {
                if (!contextSnapshot.UnscheduledDemandKeys.Contains(k))
                    contextSnapshot.UnscheduledDemandKeys.Add(k);
            }
        }

        using (var fs = new System.IO.FileStream(
                   System.IO.Path.Combine(dir, "context.json"),
                   System.IO.FileMode.Create, System.IO.FileAccess.Write,
                   System.IO.FileShare.Read, bufferSize: 1 << 20))
        {
            System.Text.Json.JsonSerializer.Serialize(fs, contextSnapshot, options);
        }

        // 「只要快照、不跑完 Phase5」：设 `APS_PHASE5_SNAPSHOT_ONLY=1` ⇒ 文件已落盘后主动结束本轮，
        //   省掉 Phase5 那 21 分钟。⚠ 本轮的失败/异常码是**调试开关造成的**，不是真实排程结论。
        if (Environment.GetEnvironmentVariable("APS_PHASE5_SNAPSHOT_ONLY") == "1")
        {
            throw new InvalidOperationException(
                "APS_PHASE5_SNAPSHOT_ONLY=1：Phase5 入参已落盘，本轮按调试开关提前结束（非真实排程失败）。");
        }
    }

    /// <summary>
    /// `context.json` 的载体：**Phase2/Phase4 运行期登记**、`request` 重建不出来的六张表。
    /// 全部摊平成字符串键/值，避免 `RoutePathKey` 这类结构体字典键导致 JSON 无法往返。
    /// </summary>
    /// <summary>
    /// **测试/离线重放用**：从快照目录读回 `context.json`（与写入端同一 JSON 选项）。
    /// 读不到或反序列化为 null ⇒ 抛异常（不得把缺失当"空快照"继续跑）。
    /// </summary>
    internal static Phase5ContextSnapshot LoadContextSnapshot(string dir)
    {
        var path = System.IO.Path.Combine(dir, "context.json");
        var options = new System.Text.Json.JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals
        };
        var snapshot = System.Text.Json.JsonSerializer.Deserialize<Phase5ContextSnapshot>(
            System.IO.File.ReadAllBytes(path), options);
        if (snapshot is null)
        {
            throw new InvalidOperationException("context.json 反序列化为 null: " + path);
        }

        return snapshot;
    }

    /// <summary>
    /// **测试/离线重放用**：把快照里的 P2 结果状态（未排键、PI 封顶/拦截）灌回一个空的
    /// <see cref="InitialScheduleResult"/>。缺这一步，重放侧 U 会归零（真实数据已实测）。
    /// </summary>
    internal static void ApplyResultSnapshotForTest(
        InitialScheduleResult schedule, Phase5ContextSnapshot snapshot)
    {
        schedule.UnscheduledDemandKeys.Clear();
        schedule.UnscheduledDemandKeys.AddRange(snapshot.UnscheduledDemandKeys);

        schedule.PiLegalQuantityCapped.Clear();
        foreach (var kv in snapshot.PiLegalQuantityCapped)
            schedule.PiLegalQuantityCapped[kv.Key] = kv.Value;

        schedule.PiLegalQuantityBlocked.Clear();
        foreach (var kv in snapshot.PiLegalQuantityBlocked)
            schedule.PiLegalQuantityBlocked[kv.Key] = kv.Value;

        schedule.AllocationTaskShare.Clear();
        foreach (var kv in snapshot.AllocationTaskShare)
            schedule.AllocationTaskShare[kv.Key] =
                kv.Value.Select(x => (x.DemandKey, x.ShareQty)).ToList();
    }

    internal sealed class Phase5ContextSnapshot
    {
        /// <summary>需求键 → 该需求自决方向（`FORWARD`/`BACKWARD`/`MIXED`）。</summary>
        public Dictionary<string, string> ResolvedDirections { get; set; } = new(StringComparer.Ordinal);

        /// <summary>执行批键 → 该批自决方向。</summary>
        public Dictionary<string, string> ResolvedBatchDirections { get; set; } = new(StringComparer.Ordinal);

        /// <summary>需求键 → `"RouteCode::PathId"`。</summary>
        public Dictionary<string, string> ChosenRoutePaths { get; set; } = new(StringComparer.Ordinal);

        /// <summary>执行批键 → `"RouteCode::PathId"`。</summary>
        public Dictionary<string, string> ChosenBatchRoutePaths { get; set; } = new(StringComparer.Ordinal);

        /// <summary>需求键 → 该需求下的执行批键清单。</summary>
        public Dictionary<string, List<string>> ExecutionBatchDraftKeys { get; set; } = new(StringComparer.Ordinal);

        /// <summary>需求键 → 该需求下各执行批的计划量。</summary>
        public Dictionary<string, List<Phase5BatchPlanEntry>> ExecutionBatchPlans { get; set; } = new(StringComparer.Ordinal);

        /// <summary>
        /// 2026-11-20（本号位）：执行批键 → **本批原始净量**（0号位 v1.7 两类小数）。
        ///
        /// <para><b>为什么必须进快照</b>：Phase5 的构成锚点要用 `Q_raw`（原始净量），
        ///   该映射由 **Phase2 落码时登记**、不是 Phase1 可从 DTO 重建的事实。
        ///   缺它的 Phase5-only 重放会退回旧口径（锚点 = Task 自身 Quantity），
        ///   实测形态即 `Task ΣShare=478 > Quantity=41`（缺口 437，11-14 旧快照正是此形态）。</para>
        /// <para>空表 = 该快照产出时还没有本映射（旧快照）⇒ 回放按旧口径，**不猜**。</para>
        /// </summary>
        public Dictionary<string, decimal> RawBatchNetByExecutionBatchKey { get; set; } = new(StringComparer.Ordinal);

        /// <summary>四本共享供给账（0号位 v2.32：重放必须逐键比对）。</summary>
        public List<Phase5LedgerRow> CommittedByEdge { get; set; } = new();
        public List<Phase5LedgerRow> ConsumedQty { get; set; } = new();
        public List<Phase5LedgerRow> ConsumedBySource { get; set; } = new();
        public List<Phase5LedgerRow> CommittedByParentSource { get; set; } = new();

        /// <summary>P2 的未排需求键（P5 用它组装 U）。缺它 ⇒ 重放 U=0（本用例已实测）。</summary>
        public List<string> UnscheduledDemandKeys { get; set; } = new();
        /// <summary>P2 的 PI 合法量封顶/拦截明细（P5 据此出真实出口码）。</summary>
        public Dictionary<string, string> PiLegalQuantityCapped { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> PiLegalQuantityBlocked { get; set; } = new(StringComparer.Ordinal);
        /// <summary>P2 的合批份额血缘（Task → (Demand, Qty)）；P5 用它生成 AllocationShares。</summary>
        public Dictionary<string, List<Phase5ShareRow>> AllocationTaskShare { get; set; } = new(StringComparer.Ordinal);
    }

    /// <summary>一条账目行（Key2/Key3 按账各自使用，空串表示不用）。</summary>
    internal sealed class Phase5ShareRow
    {
        public string DemandKey { get; set; } = string.Empty;
        public decimal ShareQty { get; set; }
    }

    internal sealed class Phase5LedgerRow
    {
        public string Key1 { get; set; } = string.Empty;
        public string Key2 { get; set; } = string.Empty;
        public string Key3 { get; set; } = string.Empty;
        public decimal Qty { get; set; }
    }

    /// <summary>`context.json` 里的单个执行批计划项（对应 `ExecutionBatchPlanEntry`，字段一一对应）。</summary>
    internal sealed class Phase5BatchPlanEntry
    {
        public string BatchKey { get; set; } = string.Empty;
        public decimal NetOutputQty { get; set; }
        public decimal PlannedProcessQty { get; set; }
    }

    /// <summary>
    /// 测试钩子：把 `context.json` 的六张表写回刚重建出来的 <see cref="ConstraintContext"/>。
    /// **只写这六张表**，其余（Routing/日历/物料/跨物料…）本就是 Phase1 产物，重建即真值。
    /// </summary>
    internal static void ApplyContextSnapshotForTest(
        ConstraintContext constraints,
        Phase5ContextSnapshot snapshot)
    {
        foreach (var kv in snapshot.ResolvedDirections)
            constraints.ResolvedDirections[kv.Key] = kv.Value;
        foreach (var kv in snapshot.ResolvedBatchDirections)
            constraints.ResolvedBatchDirections[kv.Key] = kv.Value;

        foreach (var kv in snapshot.ChosenRoutePaths)
        {
            if (TryParseRoutePath(kv.Value, out var key))
                constraints.ChosenRoutePaths[kv.Key] = key;
        }

        foreach (var kv in snapshot.ChosenBatchRoutePaths)
        {
            if (TryParseRoutePath(kv.Value, out var key))
                constraints.ChosenBatchRoutePaths[kv.Key] = key;
        }

        foreach (var kv in snapshot.ExecutionBatchDraftKeys)
            constraints.ExecutionBatchDraftKeys[kv.Key] = new List<string>(kv.Value);

        foreach (var kv in snapshot.ExecutionBatchPlans)
        {
            var entries = new List<ExecutionBatchPlanEntry>(kv.Value.Count);
            foreach (var entry in kv.Value)
            {
                entries.Add(new ExecutionBatchPlanEntry(
                    entry.BatchKey, entry.NetOutputQty, entry.PlannedProcessQty));
            }

            constraints.ExecutionBatchPlans[kv.Key] = entries;
        }

        // 四本账（v2.32）
        constraints.SharedSupplyCommittedByEdge.Clear();
        foreach (var row in snapshot.CommittedByEdge)
            constraints.SharedSupplyCommittedByEdge[(row.Key1, row.Key2)] = row.Qty;
        constraints.SharedSupplyConsumedQty.Clear();
        foreach (var row in snapshot.ConsumedQty)
            constraints.SharedSupplyConsumedQty[row.Key1] = row.Qty;
        constraints.SharedSupplyConsumedBySource.Clear();
        foreach (var row in snapshot.ConsumedBySource)
            constraints.SharedSupplyConsumedBySource[(row.Key1, row.Key2)] = row.Qty;
        constraints.SharedSupplyCommittedByParentSource.Clear();
        foreach (var row in snapshot.CommittedByParentSource)
            constraints.SharedSupplyCommittedByParentSource[(row.Key1, row.Key2, row.Key3)] = row.Qty;

        // 2026-11-20：旧快照无此表 ⇒ 保持空表（按旧锚点回放，不猜）。
        foreach (var kv in snapshot.RawBatchNetByExecutionBatchKey)
            constraints.RawBatchNetByExecutionBatchKey[kv.Key] = kv.Value;
    }

    /// <summary>解析 `"RouteCode::PathId"`（口径同 `RoutePathKey.ToString()`）。</summary>
    private static bool TryParseRoutePath(string? text, out RoutePathKey key)
    {
        key = default;
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        var sep = text.LastIndexOf("::", StringComparison.Ordinal);
        if (sep < 0)
        {
            return false;
        }

        if (!int.TryParse(text.Substring(sep + 2), out var pathId))
        {
            return false;
        }

        key = RoutePathKey.Of(text.Substring(0, sep), pathId);
        return true;
    }

    /// <summary>
    /// 测试钩子：驱动 Phase5 压实 —— **逐字同一个** <see cref="CompactGaps"/> 入口，不含任何桩。
    /// 供「Phase5 快照重放」测试使用（见 <c>LPS.APS.Tests/Unit/PhaseFiveReplayTests.cs</c>）。
    /// </summary>
    internal static void CompactGapsForTest(
        List<FinalTaskDraft> tasks, DomainSolveRequest request, ConstraintContext constraints)
        => CompactGaps(tasks, request, constraints);

    /// <summary>
    /// 测试钩子：驱动 Phase5 段内 Setup 序列优化 —— **逐字同一个** <see cref="OptimizeSetupSequences"/> 入口。
    /// 生产里它紧跟在 <see cref="CompactGaps"/> 之后、硬校验之前，重放必须照同序调用，否则验的不是真相。
    /// </summary>
    internal static void OptimizeSetupSequencesForTest(
        List<FinalTaskDraft> tasks, DomainSolveRequest request, ConstraintContext constraints)
        => OptimizeSetupSequences(tasks, request, constraints);

    /// <summary>
    /// 测试钩子：**逐字同一个** <see cref="RepairCrossMaterialInversions"/> 入口
    /// （生产里紧跟 Phase4 结果合并、先在快照之前执行）。
    /// </summary>
    internal static void RepairCrossMaterialInversionsForTest(
        List<FinalTaskDraft> tasks, DomainSolveRequest request, ConstraintContext constraints,
        int? maxRepairs = null)
        => RepairCrossMaterialInversions(tasks, request, constraints, maxRepairs ?? MaxCrossMaterialRepairs);

    /// <summary>
    /// 测试钩子：生成 TaskDependency —— **逐字同一个** <see cref="GenerateTaskDependencies"/> 实现，
    /// 即硬校验建边用的那一份（重放侧用它检查压实后是否越序）。
    /// </summary>
    internal List<FinalTaskPeggingDraft> GenerateTaskDependenciesForTest(
        List<FinalTaskDraft> tasks, DomainSolveRequest request, ConstraintContext constraints)
        => GenerateTaskDependencies(tasks, request, constraints);

    /// <summary>
    /// 2026-11-14｜**同资源重叠探针**（`APS_P5_OVERLAP_PROBE=1` 时启用；未设 ⇒ 第一行即返回，零行为变更）。
    ///
    /// <para>用途：判定「同资源两任务重叠」是 <b>Phase2/4 排出来的</b>，还是 <b>Phase5 压实/Setup 优化移动出来的</b>。
    /// 在 Phase5 的 ENTRY / AFTER_COMPACT / AFTER_SETUP 三个时点各调一次，逐行追加到
    /// `APS_P5_OVERLAP_OUT`（默认 `%TEMP%/p5_overlap.txt`）。</para>
    ///
    /// <para>判据与 <c>ValidateHardResult</c> 第 1 项**逐字相同**：占用起点 = PlannedStart − Setup，
    /// 半开区间 <c>a.Start &lt; b.End &amp;&amp; a.End &gt; b.Start</c>；零时长窗（Start ≥ End）不参与。</para>
    /// </summary>
    internal static void ProbeOverlaps(string tag, IReadOnlyList<FinalTaskDraft> tasks)
    {
        try
        {
            if (!string.Equals(Environment.GetEnvironmentVariable("APS_P5_OVERLAP_PROBE"), "1", StringComparison.Ordinal))
            {
                return;
            }

            var targetRes = int.TryParse(
                Environment.GetEnvironmentVariable("APS_P5_OVERLAP_RESOURCE"), out var parsed) && parsed > 0
                ? parsed
                : 1000025577;

            var outPath = Environment.GetEnvironmentVariable("APS_P5_OVERLAP_OUT");
            if (string.IsNullOrWhiteSpace(outPath))
            {
                outPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "p5_overlap.txt");
            }

            var perResource = new Dictionary<int, int>();
            var samples = new List<string>();
            var totalOverlaps = 0;

            foreach (var group in tasks
                         .Where(t => t.ResourceId is not null)
                         .GroupBy(t => t.ResourceId!.Value))
            {
                var rows = group
                    .Where(t => t.PlannedStartTime.AddMinutes(-(double)t.SetupTime) < t.PlannedEndTime)
                    .OrderBy(t => t.PlannedStartTime)
                    .ToList();

                for (var i = 0; i < rows.Count - 1; i++)
                {
                    var a = rows[i];
                    var b = rows[i + 1];
                    var aStart = a.PlannedStartTime.AddMinutes(-(double)a.SetupTime);
                    var bStart = b.PlannedStartTime.AddMinutes(-(double)b.SetupTime);

                    if (aStart < b.PlannedEndTime && a.PlannedEndTime > bStart)
                    {
                        totalOverlaps++;
                        perResource[group.Key] = perResource.GetValueOrDefault(group.Key) + 1;
                        if (samples.Count < 5)
                        {
                            samples.Add(
                                $"Res{group.Key}: {a.FinalDraftId}[{aStart:MM-dd HH:mm:ss}-{a.PlannedEndTime:HH:mm:ss}]"
                                + $" x {b.FinalDraftId}[{bStart:MM-dd HH:mm:ss}-{b.PlannedEndTime:HH:mm:ss}]");
                        }
                    }
                }
            }

            var targetTasks = tasks.Count(t => t.ResourceId == targetRes);
            var line = $"[{DateTime.Now:O}] {tag}"
                + $" tasks={tasks.Count} overlaps={totalOverlaps} resourcesWithOverlap={perResource.Count}"
                + $" targetRes={targetRes} targetTasks={targetTasks}"
                + $" targetOverlaps={perResource.GetValueOrDefault(targetRes)}"
                + $" | e.g. {string.Join(" ; ", samples)}";

            System.IO.File.AppendAllText(outPath, line + Environment.NewLine);
        }
        catch
        {
            // 探针失败绝不影响跑批
        }
    }

    /// <summary>
    /// **2026-11-16｜跨物料 TaskDependency 越序取证探针（1号位，只读）**。
    ///
    /// <para>与 <see cref="ProbeOverlaps"/> 同款：只回答「此刻的 tasks 里，父件首道是否早于子件末道」。
    /// 复用 <see cref="GenerateCrossMaterialDependencies"/> + <see cref="CheckTaskDependencies"/> 的**同一份**判据，
    /// 在 AFTER_PHASE2 / AFTER_PHASE4 各跑一次，即可判定越序是 Phase2 就存在、还是 Phase4 之后才冒出来。</para>
    ///
    /// <para>零行为变化：仅当 <c>APS_P5_XMAT_PROBE=1</c> 时工作；输出到 <c>APS_P5_XMAT_OUT</c>（默认 /tmp/p5_xmat.txt）。</para>
    /// </summary>
    internal static void ProbeCrossMaterial(
        string tag,
        List<FinalTaskDraft> tasks,
        DomainSolveRequest request,
        ConstraintContext constraints)
    {
        try
        {
            if (!string.Equals(Environment.GetEnvironmentVariable("APS_P5_XMAT_PROBE"), "1", StringComparison.Ordinal))
            {
                return;
            }

            var outPath = Environment.GetEnvironmentVariable("APS_P5_XMAT_OUT");
            if (string.IsNullOrWhiteSpace(outPath))
            {
                outPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "p5_xmat.txt");
            }

            var deps = GenerateCrossMaterialDependencies(tasks, request, constraints);
            var taskDict = tasks.ToDictionary(t => t.FinalDraftId);
            var violations = new List<string>();

            foreach (var dep in deps)
            {
                if (!taskDict.TryGetValue(dep.UpstreamFinalDraftId, out var up)
                    || !taskDict.TryGetValue(dep.DownstreamFinalDraftId, out var down))
                {
                    continue;
                }

                var earliest = up.PlannedEndTime.AddMinutes((double)dep.LagTime);
                if (down.PlannedStartTime >= earliest) continue;

                if (violations.Count < 8)
                {
                    violations.Add(
                        $"上游[{up.StageCode}/{up.OperationCode} src={up.SourceDraftId}] end={up.PlannedEndTime:MM-dd HH:mm:ss}"
                        + $" × 下游[{down.StageCode}/{down.OperationCode} src={down.SourceDraftId}] start={down.PlannedStartTime:MM-dd HH:mm:ss} lag={dep.LagTime}");
                }
            }

            var line = $"[{DateTime.Now:O}] {tag} tasks={tasks.Count} deps={deps.Count} violations={violations.Count}"
                + (violations.Count > 0 ? " | " + string.Join(" ; ", violations) : string.Empty);
            System.IO.File.AppendAllText(outPath, line + Environment.NewLine);
        }
        catch
        {
            // 探针失败绝不影响跑批
        }
    }

    private static void CompactGaps(
        List<FinalTaskDraft> tasks,
        DomainSolveRequest request,
        ConstraintContext constraints,
        CancellationToken cancellationToken = default)
    {
        // 避免过早生产：BACKWARD/MIXED 的 JIT 倒排锚点不前拉（V1 最小口径，只做 FORWARD 压实）。
        // P1 整改（0号位 2026-10-09《未命名的Markdown文件 (3)(1).md》§一 第 3 行）：判据由 **Run 级原始策略值**
        //   改为 **本需求自决方向**（Phase2 登记于 `constraints.ResolvedDirections`）。
        //   Run 级 FORWARD/BACKWARD ⇒ 全量同向 ⇒ 与整改前逐字一致；Run 级 AUTO ⇒ 逐需求判定 ——
        //   自决为 FORWARD 的需求参与压实，自决为 BACKWARD/MIXED 的（JIT 倒排锚点）仍整体跳过、绝不前拉。
        // NEW-P1-01（0号位 2026-10-09《APS_V1_3_20261009.md》§六.2）：门控**必须批级可见** ——
        //   同一需求多执行批可有不同方向；若只按**需求级**单值判，则「最后落定批为 BACKWARD」会把
        //   该需求**全部** Task（含 FORWARD 批）挡在压实之外 ⇒ 与「优化FORWARD批」要求不符。
        //   故本门控 = 需求级原有条件 **或** 任一 Task 按批级判定为 FORWARD（**并集**）：
        //   需求级为真时必然放行（对既有单批/无批键输入 ⇒ 与整改前逐字一致，零回归）。
        if (!request.LogicalProductionDemands.Any(d => IsForwardDemand(d.LogicalDemandKey, request, constraints))
            && !tasks.Any(t => IsForwardTask(t, request, constraints)))
        {
            return;
        }
        SolverDiagnostics.CountPhase5CompactionRun();

        // ── 2026-10-28：**差分对照开关**（只用于证明「连续数组扫描」与整改前逐位等价）──
        //   设 `APS_PHASE5_LEGACY_RESOURCE_SCAN=1` ⇒「5) 保序界」退回**原对象扫描**实现；
        //   未设（生产默认）⇒ 走连续数组。两条路径判据同源，只有取数方式不同。
        //   用途：同一份快照跑两遍、对比压实后的时间表**逐位相同**，等价性有实测证据，不靠嘴说。
        //   性能优化红线之一是「结果逐位相同」——本开关就是那条线的取证手段，不是第二套算法。
        var legacyResourceScan =
            Environment.GetEnvironmentVariable("APS_PHASE5_LEGACY_RESOURCE_SCAN") == "1";

        long swCgPrep = SolverDiagnostics.HotspotStart();
        var occupancy = PhaseFourLocalRepair.BuildResourceOccupancy(tasks, constraints);
        lock (CrossRepairBreakdownGate)
        {
            LastCrossRepairBreakdown.Clear();
        }
        var swSub = System.Diagnostics.Stopwatch.StartNew();
        var immovable = PhaseFourLocalRepair.IdentifyImmovableTasks(request, tasks);
        swSub.Stop();
        AddBreakdown("IdentifyImmovable", swSub.Elapsed.TotalMilliseconds);
        var demandByKey = request.LogicalProductionDemands.ToDictionary(d => d.LogicalDemandKey);

        // P1 整改：非 FORWARD 需求（BACKWARD/MIXED 的 JIT 倒排锚点）**整体按不可移动处理** ⇒
        //   只作同资源序界，绝不前拉（避免过早生产）。这正是既有注释「BACKWARD/MIXED 锚点整体跳过」的
        //   落实处：整改前靠「整 Run 门控」达成，整改后靠「逐需求门控」达成
        //   ⇒ AUTO 下自决为 FORWARD 的需求得以压实，而非 FORWARD 需求仍被完整保护。
        foreach (var t in tasks)
        {
            // NEW-P1-01：**逐 Task** 按批级方向判定（`ExecutionBatchDraftKey` → 需求级 → Run 级）。
            //   ⇒ 同一需求下 BACKWARD 批的 JIT 锚点被完整保护，FORWARD 批仍可参与优化。
            if (!IsForwardTask(t, request, constraints))
            {
                immovable.Add(t.FinalDraftId);
            }
        }

        // ── 2026-10-28（run39：Phase5 硬校验 `TaskDependency 违反时间约束` ⇒ `FinalTask=0`）──
        //   **取图口径不对称**：本方法算 floor 用 `TryGetRoutingGraph(任务自身 RouteCode/PathId)`（Q-3 红线：
        //   缺任一 ⇒ false，**不得**按物料猜唯一 Path）；而校验边的生成方 `GenerateTaskDependencies`
        //   走 `TryGetGraphForBatch`（批键/需求键优先，最后回落 `TryGetSingleRoutingGraph`）。
        //   ⇒ 存在一类 Task：**校验方看得见前序边，压实方看不见 floor** ⇒ 被前拉到上游之前。
        //   处置（**不猜路径**、不降目标）：只在该缺口成立时把该 Task 记为不可移动 ——
        //     ① 自身取不到图（`TryGetRoutingGraph` false），**且**
        //     ② 校验方按批键/需求键能取到图（`TryGetGraphForBatch` true，即**确实会建边**）。
        //   两个条件同时成立才冻结；②不成立 ⇒ 根本没有边，照旧可压实（零回归）。
        foreach (var t in tasks)
        {
            if (constraints.TryGetRoutingGraph(t.MaterialId, t.RouteCode, t.PathId, out _))
            {
                continue;
            }

            if (demandByKey.TryGetValue(t.SourceDraftId, out var ownDemand) &&
                TryGetGraphForBatch(constraints, t.ExecutionBatchDraftKey, ownDemand, out _))
            {
                immovable.Add(t.FinalDraftId);
            }
        }

        SolverDiagnostics.HotspotEnd(swCgPrep, SolverDiagnostics.Hotspot.Phase5CompactPrep);

        long swCgIndex = SolverDiagnostics.HotspotStart();
        // P1-02 性能加固：三重索引消除每 Task 全表扫描（O(n²)→O(n·k)），10万 Task 标定前置。
        var index = TaskIndex.Build(tasks, demandByKey);

        // ── 2026-10-28：`tasks` 原位下标表（落地移动的定位由 O(n) 降为 O(1)）──
        //   原实现每落地一次移动就 `tasks.IndexOf(task)`，而 `tasks` 是**全部** Task 的大列表
        //   ⇒ 单次 O(n)、整趟 O(n²)。实测（PV190，42,501 需求）：Phase5 压实跑 12 分钟仍未完成，
        //   `dotnet-stack` 连采 6 次 6/6 落在 `CompactGaps`，其中 4/6 直接停在 `List.IndexOf`。
        //   `tasks` 全程**无插入、无删除**，只在原下标替换引用 ⇒ 下标一次算好永久有效。
        //   等价性：`FinalTaskDraft` 是 `sealed class` 且未覆写 `Equals`/`GetHashCode`
        //   ⇒ 字典默认比较器即引用比较，与 `List.IndexOf`（`EqualityComparer<T>.Default`）逐位等价。
        var positionInTasks = new Dictionary<FinalTaskDraft, int>(tasks.Count);
        for (int i = 0; i < tasks.Count; i++)
        {
            positionInTasks.TryAdd(tasks[i], i);
        }

        // ── 2026-10-28：**占用起点缓存**（`PlannedStartTime − SetupTime`）──
        //   下面「5) 保序界」要对**同资源的每一个 Task** 各算一次这个值：单资源 n 条 ⇒ 整趟 O(n²) 次重算。
        //   实测（PV190，42,501 Task，run39）：Phase5 跑到 561 s 时 `dotnet-stack` 12/12 采样全部停在
        //   `CompactGaps` 自身体内（不是任何子调用），折合 **≈311 ns / 次内层迭代**；两条属性读取远到不了
        //   这个数，贵的是每轮都做的 `(double)decimal` 转换 + `TimeSpan.FromMinutes`。
        //   ⇒ 一次算好、落定时同步刷新，内层循环退化为「字典取值 + 两个比较」。
        //   **等价性**：全文件写 `tasks[...] = ...` 的只有 3 处 —— 本方法的「落地移动」一处，
        //   以及 `OptimizeSegment` 里的「段内回写」「锚点回写」两处；后两者属**另一个方法**，与本法互不影响。
        //   本法只有落地移动一处 ⇒ 只在那里刷新，刷新值恒等于 `movedTask` 的
        //   `PlannedStartTime − FromMinutes(SetupTime)`（`WithTimes` 不改 SetupTime，故与就地重算逐位相同）。
        //   键比较器与 `positionInTasks` 同源（sealed class 无 `Equals` 覆写 ⇒ 引用比较）。
        var occStartByTask = new Dictionary<FinalTaskDraft, DateTime>(tasks.Count);
        for (int i = 0; i < tasks.Count; i++)
        {
            var t = tasks[i];
            occStartByTask[t] = t.PlannedStartTime - TimeSpan.FromMinutes((double)t.SetupTime);
        }

        // ── 2026-10-28：**同资源连续数组**（下面「5) 保序界」的唯一热点）──
        //   该内层循环在 PV190 上约 **18 亿轮**（`Σ_资源 (该资源 Task 数)²`）—— 全是**散在堆上的对象**，
        //   每轮要跨对象取 `PlannedEndTime`，缓存未命中占了绝大部分（上一版已把 `(double)decimal`
        //   转换和 `TimeSpan.FromMinutes` 摘掉，实测仍 ≈311 ns/轮）。
        //   ⇒ 把该资源要用的两个量**按资源打成连续 `long[]`**（占用起点 ticks / 结束 ticks），
        //     顺序扫一遍就是一次顺序读。42,501 条 Task 的两条数组合计 ≈680KB，单核 L2 装得下。
        //   **等价性**：`long` ticks 比较与 `DateTime` 比较同序（`DateTime` 比较即比 ticks）；
        //     数组下标与 `index.ByResource[rid]` **严格同序**（落地移动时 `index.Replace` 是原位替换，
        //     不增删元素），故「跳过自身」仍按原引用的 `ReferenceEquals` 判定 —— **一个 Task 都不漏判**。
        var resourceOccStartTicks = new Dictionary<int, long[]>(index.ByResource.Count);
        var resourceEndTicks = new Dictionary<int, long[]>(index.ByResource.Count);
        var slotInResource = new Dictionary<FinalTaskDraft, int>(tasks.Count);
        foreach (var kv in index.ByResource)
        {
            var sameResourceTasks = kv.Value;
            var occArr = new long[sameResourceTasks.Count];
            var endArr = new long[sameResourceTasks.Count];
            for (int i = 0; i < sameResourceTasks.Count; i++)
            {
                var t = sameResourceTasks[i];
                var tOcc = occStartByTask.TryGetValue(t, out var cachedOcc)
                    ? cachedOcc
                    : t.PlannedStartTime - TimeSpan.FromMinutes((double)t.SetupTime);
                occArr[i] = tOcc.Ticks;
                endArr[i] = t.PlannedEndTime.Ticks;
                slotInResource.TryAdd(t, i);
            }

            resourceOccStartTicks[kv.Key] = occArr;
            resourceEndTicks[kv.Key] = endArr;
        }

        // demand → 当前完成时间（跨物料动态 floor 用），随压实推进刷新
        var completionByDemand = tasks
            .GroupBy(t => t.SourceDraftId)
            .ToDictionary(g => g.Key, g => g.Max(t => t.PlannedEndTime));

        // 0号位 v1.5：时间未定/`SH_LINKED` 切片的时点 = 子件已排 Task 完工 + 跨物料 Lag（此处按压实后位置）
        DateTime TaskDerivedFloorForCompaction(string demandKey)
        {
            if (!constraints.CrossMaterialParentToChildren.TryGetValue(demandKey, out var children)
                || children.Count == 0)
            {
                return default;
            }
            var floor = default(DateTime);
            foreach (var childKey in children)
            {
                if (!completionByDemand.TryGetValue(childKey, out var childEnd)) continue;
                if (constraints.CrossMaterialLagMinutes.TryGetValue((demandKey, childKey), out var lagMinutes))
                    childEnd = childEnd.AddMinutes((double)lagMinutes);
                if (childEnd > floor) floor = childEnd;
            }
            return floor;
        }

        // 全局按加工开始时间升序处理：Routing 前序/跨物料子件/同 PI 连续份额先于当前 Task 处理，
        // 它们的 floor 用压实后的最新位置（只提前 → 后继 floor 只会更低，安全）。
        var order = tasks
            .Where(t => !immovable.Contains(t.FinalDraftId))
            .OrderBy(t => t.PlannedStartTime)
            .ToList();

        SolverDiagnostics.HotspotEnd(swCgIndex, SolverDiagnostics.Hotspot.Phase5CompactIndex);

        long swCgLoop = SolverDiagnostics.HotspotStart();
        // 供给不足**不静默**（0号位 2026-10-26 四份整改单 P0 ③）：旧实现 `continue` 之后整个需求跳过压实，
        //   结果与「本来就无需压实」**完全同形**，下游分不出「缺料压不动」。需求级去重。
        var materialShortReported = new HashSet<string>(StringComparer.Ordinal);
        // 2026-12-11：主循环分段计时（纯观测），用于定位 13.6 s 的真实构成。
        double tMat = 0, tPred = 0, tDyn = 0, tCont = 0, tRes = 0, tSlot = 0;
        foreach (var task in order)
        {
            // R11-2：压实主循环检查点（PV190 实测本循环单跑 12 分钟，此前不可中断）
            cancellationToken.ThrowIfCancellationRequested();

            if (!demandByKey.TryGetValue(task.SourceDraftId, out var demand))
                continue;

            // 非资源工序 Task（UNCONSTRAINED/WAIT_ONLY，ResourceId=NULL，0号位 2026-09-22 裁决）不占资源：
            // 压实本质是「减少资源空档等待」，非资源 Task 无资源日历/无占用，不参与资源压实 → 时间保持不变（保守）。
            if (task.ResourceId is not int resourceId)
                continue;

            var setup = TimeSpan.FromMinutes((double)task.SetupTime);
            var totalDuration = (task.PlannedEndTime - task.PlannedStartTime) + setup;
            // 缓存未命中时**就地重算**（与缓存值逐位相同）—— 保证「同一对象引用在 `tasks` 里出现两次」
            // 这类边角情形也不会抛异常，行为与原实现（`positionInTasks` 未命中即 `continue`）一致。
            var myOccStart = occStartByTask.TryGetValue(task, out var cachedMyOcc)
                ? cachedMyOcc
                : task.PlannedStartTime - setup;

            // ── floor（占用开始时间口径，与 Phase2/Phase4 的 FindForwardSlot 用法一致）──
            var floor = request.PlanningStart;

            // 1) 物料可用时间（多段 Quantity-Time）；总量不足 → 保持原位不动
            var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            var materialFloor = PhaseFourLocalRepair.GetMaterialEarliestTime(
                demand.AllocationSequence, demand.NetOutputQty, constraints, request.PlanningStart, out var sufficient,
                TaskDerivedFloorForCompaction(demand.LogicalDemandKey));
            tMat += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
            if (!sufficient)
            {
                if (materialShortReported.Add(task.SourceDraftId))
                {
                    constraints.TraceNotes.Add(new SolveTraceNote
                    {
                        Key = task.SourceDraftId,
                        ReasonCode = "PHASE5_MATERIAL_INSUFFICIENT",
                        Message = $"需求 `{task.SourceDraftId}`（物料 {demand.MaterialId}，"
                                  + $"AllocationSequence {demand.AllocationSequence}）"
                                  + $"供给累计量不足 `NetOutputQty={demand.NetOutputQty}` "
                                  + "⇒ **整个需求跳过压实**（`CompactGaps` 保持原位不动）。"
                                  + "这是「缺料压不动」，**不是「本来就无需压实」**；供给补齐后需重算。",
                        Level = "Warning"
                    });
                }
                continue;
            }
            if (materialFloor > floor) floor = materialFloor;

            // 2) Routing 前序（同 Demand，含 Lag；Split 多前序 Task 取最大完成）
            // 0号位 2026-09-29 裁决 §5.3：节点身份 = (StageCode, OperationCode)
            // ── 2026-10-28（run39：Phase5 硬校验 `TaskDependency 违反时间约束`，FinalTask=0）──
            //   `constraints.TryGetRoutingGraph(material, task.RouteCode, task.PathId, …)` 按 **Task 自身**
            //   路径身份精确取图，`PhaseOneConstraintBuilder.cs` 明定 Fail Closed：
            //     RouteCode 空 / PathId 为 null ⇒ **返回 false，不得退回「按物料猜唯一 Path」**（Q-3 红线）。
            //   ⇒ 取不到图时本段**不施加 Routing 前序 floor**。若就此放行压实，该 Task 会被前拉到上游之前
            //     ⇒ 正是 run39 的 `TaskDependency 违反时间约束`。
            //   故此类 Task **一律按不可移动处理**（与「非 FORWARD 需求」同一处置口径，见上方 `immovable`），
            //   **不猜路径**、也**不前拉**。取图成功时行为与整改前逐字一致。
            var tPred0 = System.Diagnostics.Stopwatch.GetTimestamp();
            if (constraints.TryGetRoutingGraph(task.MaterialId, task.RouteCode, task.PathId, out var graph) &&
                graph.Dependencies.TryGetValue(
                    OperationNodeKey.Of(task.StageCode, task.OperationCode), out var preds) &&
                index.BySource.TryGetValue(task.SourceDraftId, out var sameTasks))
            {
                foreach (var pred in preds)
                {
                    foreach (var predTask in sameTasks)
                    {
                        if (predTask.StageCode != pred.From.StageCode) continue;
                        if (predTask.OperationCode != pred.From.OperationCode) continue;
                        var predEnd = predTask.PlannedEndTime.AddMinutes((double)pred.LagTime);

                        // ── R09-③（2026-10-29）：跨 Stage 时「中间无 Routing Stage」的提前期必须压住 floor ──
                        //   不补这一支，本方法会把 Phase2 已经让出来的那段时间**又压回去**
                        //   （实测 STAGE3 被 Phase2 排到 05:00，压实后回 01:00 ⇒ 等于没改）。
                        predEnd = RoutelessLeadTimePolicy.Advance(
                            constraints.Request, constraints, demand, pred.From.StageCode, task.StageCode, predEnd);

                        if (predEnd > floor) floor = predEnd;
                    }
                }
            }

            tPred += System.Diagnostics.Stopwatch.GetTimestamp() - tPred0;

            // 3) 跨物料子件完成时间（块4：任务喂任务）；子件未排 → 保持原位不动
            var tDyn0 = System.Diagnostics.Stopwatch.GetTimestamp();
            var dynFloor = PhaseFourLocalRepair.GetDynamicMaterialFloor(
                task.SourceDraftId, constraints, completionByDemand, out var childUnavailable);
            tDyn += System.Diagnostics.Stopwatch.GetTimestamp() - tDyn0;
            if (childUnavailable) continue;
            if (dynFloor > floor) floor = dynFloor;

            // 4) P0-08：同 PI 自由份额不得早于连续份额完成（用压实后的最新完成时间；索引直达）
            var tCont0 = System.Diagnostics.Stopwatch.GetTimestamp();
            if (!demand.IsContinuation && !string.IsNullOrEmpty(demand.ProductionInstructionNo) &&
                index.ContinuationByPi.TryGetValue(demand.ProductionInstructionNo!, out var contTasks))
            {
                foreach (var contTask in contTasks)
                {
                    if (contTask.SourceDraftId == task.SourceDraftId) continue;
                    if (contTask.PlannedEndTime > floor) floor = contTask.PlannedEndTime;
                }
            }

            tCont += System.Diagnostics.Stopwatch.GetTimestamp() - tCont0;

            // 4.5) ── 2026-12-16 D1-a 第二步：链首无 OP 段提前期（From=空）──────────────
            //   本需求首工序在链首段之后、**无 Routing 前序 Task** ⇒ 上面 2) 的
            //   `RoutelessLeadTimePolicy.Advance`（只认中间段）走不到，floor 会漏掉链首 LT
            //   ⇒ 压实把 Phase2 已让出的前置时间**又压回 PlanningStart**（凭空起排）。
            //   反例 `A1第二步_Phase5压实不得抹掉链首下界_FORWARD有限产能` 实测开工被拉回 00:00。
            //   与 Phase2 起排判定**同一份** `AdvanceHead`（直读 From=空 段，按 ToStage 命中）。
            //   时间原点 = PlanningStart（链首段前无真实 Task），再与既有 floor 取 max（不双计）。
            //   无链首段的需求 ⇒ AdvanceHead 原值返回 ⇒ floor 不变（零回归）。
            var headFloor = RoutelessLeadTimePolicy.AdvanceHead(
                request, constraints, demand, task.StageCode, request.PlanningStart);
            if (headFloor > floor) floor = headFloor;

            // 5) 保序界：同资源不得越过前序 Task 占用末端（floor）/后继 Task 占用起点（ceil）——绝不重排序
            //   2026-10-28：扫描对象改为**连续 `long[]`**（见上方「同资源连续数组」）。判据**逐字未变**：
            //     · 占用起点 **<** 自身  ⇒ 用其结束时间抬 floor（取最大）
            //     · 否则（含**相等**）   ⇒ 用其占用起点压 ceil（取最小）
            //   与 `foreach` 的唯一差别是拿数组下标取数，而两条数组与 `index.ByResource[rid]` 严格同序、
            //   「跳过自身」仍用原引用的 `ReferenceEquals` ⇒ 判定集与整改前**完全相同**。
            //   floor/ceil 均用 `AddTicks` 在原值上平移，**保留原 DateTimeKind**（`new DateTime(ticks)`
            //   会把 Kind 打成 Unspecified，虽不改比较结果，但没必要留这种差异）。
            var orderCeil = DateTime.MaxValue;
            var tRes0 = System.Diagnostics.Stopwatch.GetTimestamp();
            if (legacyResourceScan && index.ByResource.TryGetValue(resourceId, out var legacySameRes))
            {
                // ── 差分对照：**整改前的原实现**，一字未改（只供 `APS_PHASE5_LEGACY_RESOURCE_SCAN=1` 使用）──
                foreach (var t in legacySameRes)
                {
                    if (ReferenceEquals(t, task)) continue;
                    var tOccStart = occStartByTask.TryGetValue(t, out var cachedT)
                        ? cachedT
                        : t.PlannedStartTime - TimeSpan.FromMinutes((double)t.SetupTime);
                    if (tOccStart < myOccStart)
                    {
                        if (t.PlannedEndTime > floor) floor = t.PlannedEndTime;
                    }
                    else if (tOccStart < orderCeil)
                    {
                        orderCeil = tOccStart;
                    }
                }
            }
            else if (!legacyResourceScan
                && resourceOccStartTicks.TryGetValue(resourceId, out var resOccTicks)
                && index.ByResource.TryGetValue(resourceId, out var sameRes))
            {
                var resEndTicks = resourceEndTicks[resourceId];
                var myOccTicks = myOccStart.Ticks;
                var floorTicks = floor.Ticks;
                var ceilTicks = long.MaxValue;
                for (int i = 0; i < resOccTicks.Length; i++)
                {
                    if (ReferenceEquals(sameRes[i], task)) continue;
                    var tOccTicks = resOccTicks[i];
                    if (tOccTicks < myOccTicks)
                    {
                        // 前序：占用末端（= 加工结束，占用窗 [start-setup, end]）作 floor
                        var tEndTicks = resEndTicks[i];
                        if (tEndTicks > floorTicks) floorTicks = tEndTicks;
                    }
                    else if (tOccTicks < ceilTicks)
                    {
                        // 后继：占用起点（含其 Setup）作 ceil
                        ceilTicks = tOccTicks;
                    }
                }

                floor = floor.AddTicks(floorTicks - floor.Ticks);
                if (ceilTicks != long.MaxValue)
                {
                    orderCeil = task.PlannedEndTime.AddTicks(ceilTicks - task.PlannedEndTime.Ticks);
                }
            }

            tRes += System.Diagnostics.Stopwatch.GetTimestamp() - tRes0;

            // floor 已不早于当前位置 → 无前拉空间
            if (floor >= task.PlannedStartTime) continue;

            // ── 日历感知槽查找（复用 Phase4 唯一实现，含 Setup 占用）──
            // 先把自身窗口从 occupancy 摘除：自身当前窗会挡住「与自己部分重叠的更早空档」，
            // 导致合法前拉被误判无槽；拒绝移动时原样加回。
            List<TimeWindow>? windows = null;
            if (occupancy.TryGetValue(resourceId, out windows))
            {
                windows.RemoveAll(w => w.Start == myOccStart && w.End == task.PlannedEndTime);
            }

            var tSlot0 = System.Diagnostics.Stopwatch.GetTimestamp();
            var slot = PhaseFourLocalRepair.FindForwardSlot(
                floor, totalDuration, resourceId, constraints, occupancy, request.PlanningEnd);
            tSlot += System.Diagnostics.Stopwatch.GetTimestamp() - tSlot0;

            if (slot == null)
            {
                // 2026-12-09（G5）：改为**有序插入**（原为尾部追加 ⇒ 破坏升序 ⇒ 下游每次找槽都要整趟重排）。
                PhaseTwoInitialScheduler.AddOccupancyWindow(
                    occupancy, null, resourceId, new TimeWindow(myOccStart, task.PlannedEndTime));
                continue;
            }

            var newStart = slot.Value.Start + setup;   // slot.Start = 占用开始（含 Setup）
            var newEnd = slot.Value.End;

            // 仅严格增益 + 不越后继序界才移动（稳定性红线）
            if (newStart >= task.PlannedStartTime || newEnd > orderCeil)
            {
                // 2026-12-09（G5）：改为**有序插入**（原为尾部追加 ⇒ 破坏升序 ⇒ 下游每次找槽都要整趟重排）。
                PhaseTwoInitialScheduler.AddOccupancyWindow(
                    occupancy, null, resourceId, new TimeWindow(myOccStart, task.PlannedEndTime));
                continue;
            }

            // ── 落地移动：替换 Task（init-only → 重建）、刷新占用/索引/完成时间 ──
            if (!positionInTasks.TryGetValue(task, out var idx))
            {
                // 2026-12-09（G5）：改为**有序插入**（原为尾部追加 ⇒ 破坏升序 ⇒ 下游每次找槽都要整趟重排）。
                PhaseTwoInitialScheduler.AddOccupancyWindow(
                    occupancy, null, resourceId, new TimeWindow(myOccStart, task.PlannedEndTime));
                continue;
            }
            var movedTask = WithTimes(task, newStart, newEnd);
            tasks[idx] = movedTask;
            // 新引用接原下标；旧引用已不在 `tasks` 中，一并摘除（防误命中陈旧下标）
            positionInTasks.Remove(task);
            positionInTasks[movedTask] = idx;
            // 占用起点同步：`WithTimes` 只改时间、不改 SetupTime ⇒ 新占用起点 = 新加工开始 − 原 setup。
            occStartByTask.Remove(task);
            occStartByTask[movedTask] = newStart - setup;
            index.Replace(task, movedTask);   // FinalTaskDraft 不可变 → 索引同步换引用，防后续读到旧位置

            // ── 2026-10-28：连续数组同步（`index.Replace` 是**原位替换**，不增删元素 ⇒ 下标不变）──
            //   漏刷新 ⇒ 后面所有 Task 读到的都是这个 Task 的**旧位置** ⇒ 序界算错（会放行越序前拉）。
            if (slotInResource.TryGetValue(task, out var packedSlot)
                && resourceOccStartTicks.ContainsKey(resourceId))
            {
                resourceOccStartTicks[resourceId][packedSlot] = (newStart - setup).Ticks;
                resourceEndTicks[resourceId][packedSlot] = newEnd.Ticks;
                slotInResource.Remove(task);
                slotInResource[movedTask] = packedSlot;
            }

            // 2026-12-09（G5）：同上，按有序插入写回（原为尾部追加）。
            PhaseTwoInitialScheduler.AddOccupancyWindow(
                occupancy, null, resourceId, new TimeWindow(newStart - setup, newEnd));

            completionByDemand[task.SourceDraftId] = index.BySource[task.SourceDraftId].Max(t => t.PlannedEndTime);
        }
        SolverDiagnostics.HotspotEnd(swCgLoop, SolverDiagnostics.Hotspot.Phase5CompactLoop);

        var cgFreq = (double)System.Diagnostics.Stopwatch.Frequency;
        SolveProgressReporter.Report("CG", "Split", 0, 0,
            $"mat={tMat * 1000.0 / cgFreq:F0}ms pred={tPred * 1000.0 / cgFreq:F0}ms"
            + $" dyn={tDyn * 1000.0 / cgFreq:F0}ms cont={tCont * 1000.0 / cgFreq:F0}ms"
            + $" res={tRes * 1000.0 / cgFreq:F0}ms slot={tSlot * 1000.0 / cgFreq:F0}ms");
    }

    /// <summary>
    /// 2026-11-21（EX-T05）：`FinalTaskDraft` 为 init-only ⇒ 只能重建。
    /// 本方法**逐字带走 `FinalTaskDraft` 的全部 30 个属性**（含 `Duration` —— `WithTimes` 当年漏了它，
    /// 只是 Scheduling 侧从未给该字段赋值、暂时无害；这里不再复制那个疏漏），只改 `IsCriticalPath`。
    /// </summary>
    private static FinalTaskDraft WithCriticalPath(FinalTaskDraft task, bool isCritical)
        => new FinalTaskDraft
        {
            FinalDraftId = task.FinalDraftId,
            SourceDraftId = task.SourceDraftId,
            MaterialId = task.MaterialId,
            FactoryId = task.FactoryId,
            StageCode = task.StageCode,
            OperationCode = task.OperationCode,
            OperationSeq = task.OperationSeq,
            TaskType = task.TaskType,
            IsCriticalPath = isCritical,
            ResourceId = task.ResourceId,
            ResourceCode = task.ResourceCode,
            RouteCode = task.RouteCode,
            PathId = task.PathId,
            Quantity = task.Quantity,
            PlannedProcessQty = task.PlannedProcessQty,
            UOM = task.UOM,
            PlannedStartTime = task.PlannedStartTime,
            PlannedEndTime = task.PlannedEndTime,
            SetupTime = task.SetupTime,
            EffectiveProcessMinutes = task.EffectiveProcessMinutes,
            Duration = task.Duration,
            SetupSource = task.SetupSource,
            Priority = task.Priority,
            IsVirtual = task.IsVirtual,
            ExecutionBatchDraftKey = task.ExecutionBatchDraftKey,
            ContinuationKey = task.ContinuationKey,
            StageExecutionBatchDraftKey = task.StageExecutionBatchDraftKey,
            StageExecutionBatchQty = task.StageExecutionBatchQty,
            ExistingMESPlanReleaseId = task.ExistingMESPlanReleaseId,
            ExecutionLockId = task.ExecutionLockId
        };

    /// <summary>P1-05：FinalTaskDraft 为 init-only，移动时重建实例（除时间外全字段原样保留，含 OperationSeq）。</summary>
    private static FinalTaskDraft WithTimes(FinalTaskDraft task, DateTime newStart, DateTime newEnd)
        => new FinalTaskDraft
        {
            FinalDraftId = task.FinalDraftId,
            SourceDraftId = task.SourceDraftId,
            MaterialId = task.MaterialId,
            FactoryId = task.FactoryId,
            StageCode = task.StageCode,
            OperationCode = task.OperationCode,
            OperationSeq = task.OperationSeq,
            TaskType = task.TaskType,
            ResourceId = task.ResourceId,
            ResourceCode = task.ResourceCode,
            RouteCode = task.RouteCode,
            PathId = task.PathId,
            Quantity = task.Quantity,
            PlannedProcessQty = task.PlannedProcessQty,
            UOM = task.UOM,
            PlannedStartTime = newStart,
            PlannedEndTime = newEnd,
            // Duration-1（**最易漏的一类**）：压实只平移**时间**，不改时长 ⇒ 有效加工原样前推。
            //   漏拷 ⇒ null ⇒ 单窗下回落值恰好等于真值 ⇒ 测试全绿、只有跨窗才炸。
            EffectiveProcessMinutes = task.EffectiveProcessMinutes,
            SetupTime = task.SetupTime,
            SetupSource = task.SetupSource,   // SetupSource 填充：压实仅移时间不重算 Setup → 透传原来源（2号位 原样落库）
            Priority = task.Priority,
            IsVirtual = task.IsVirtual,
            // v1.6 §1：重建 Task 必须逐字带走身份键（漏拷 = 下游静默丢执行批/连续份额身份）
            ExecutionBatchDraftKey = task.ExecutionBatchDraftKey,
            ContinuationKey = task.ContinuationKey,
            StageExecutionBatchDraftKey = task.StageExecutionBatchDraftKey,
            StageExecutionBatchQty = task.StageExecutionBatchQty,
            ExistingMESPlanReleaseId = task.ExistingMESPlanReleaseId,
            ExecutionLockId = task.ExecutionLockId
        };

    // ═══════════════════════════════════════════════════════════
    // P1-02 item1（夜间 FULL）：Setup 有界序列优化（v1.2 §14-§16）
    // ═══════════════════════════════════════════════════════════

    /// <summary>
    /// Setup 序列优化的**回落**时限（秒）。只在冻结 `CandidateGuardrailBlock` 三档
    /// （`NormalMs`/`SoftMs`/`LocalHardMs`）缺失或非法时使用，见 <see cref="SetupSearchBudget"/>。
    /// （0号位 红线「Setup 搜索不得破坏夜间总体性能目标」；相对约 15 分钟总目标留足余量。
    /// 治理入口已改为三档，本常量仅作配置异常时的兜底，不再自造治理字段）。
    /// </summary>
    private const int SetupSearchGlobalTimeLimitSeconds = 120;

    /// <summary>
    /// R11（2026-10-29）：Phase5 Setup 序列优化的**三档限时**，取自冻结 `CandidateGuardrailBlock`
    /// （载体 `DomainSolveRequest.CandidateGuardrail`，整块透传）。三档语义与落点：
    ///   · <see cref="NormalSeconds"/>（`NormalMs`，正常预算）—— 用尽后**不再开新的生产窗口/新段**（窗口循环 `return`）；
    ///   · <see cref="SoftSeconds"/>（`SoftMs`，软超时）—— 用尽后**停止当前段的邻域枚举**，直接采用当前 best；
    ///   · <see cref="LocalHardSeconds"/>（`LocalHardMs`，局部硬上限）—— 用尽后**立即中止**整个序列优化
    ///     （单个段仿真冲过软超时时的兜底）。
    /// 红线：三档**只约束可选优化层**。任何一档生效时返回的都是「已完整硬合法」的当前 best
    ///   （`bestOrder`/`bestSim` 初值即段基线；候选只在不新增延期、不升总延期、Setup 严格下降时被接受），
    ///   因此不产生未排、不改批方向、不降低任何目标 —— 对应 0号位 R11「保留完整硬合法基础解的复检」。
    /// 三档配置缺失或非法（任一 ≤ 0，或 正常≤软≤硬 不成立）时**不默默当成「无限」或「0」**：
    ///   回落到 <see cref="SetupSearchGlobalTimeLimitSeconds"/> 单档，并留 Warning 级 TraceNote。
    /// </summary>
    private readonly struct SetupSearchBudget
    {
        public double NormalSeconds { get; }
        public double SoftSeconds { get; }
        public double LocalHardSeconds { get; }

        private SetupSearchBudget(double normalSeconds, double softSeconds, double localHardSeconds)
        {
            NormalSeconds = normalSeconds;
            SoftSeconds = softSeconds;
            LocalHardSeconds = localHardSeconds;
        }

        public static SetupSearchBudget From(DomainSolveRequest request, out bool fellBack)
        {
            fellBack = false;
            // 载体：`DomainSolveRequest.StrategySnapshot`（`SolverStrategySnapshot`）的 `CandidateGuardrail` 整块
            var guardrail = request.StrategySnapshot?.CandidateGuardrail;

            if (guardrail != null &&
                guardrail.NormalMs > 0 && guardrail.SoftMs > 0 && guardrail.LocalHardMs > 0 &&
                guardrail.NormalMs <= guardrail.SoftMs && guardrail.SoftMs <= guardrail.LocalHardMs)
            {
                return new SetupSearchBudget(
                    guardrail.NormalMs / 1000.0,
                    guardrail.SoftMs / 1000.0,
                    guardrail.LocalHardMs / 1000.0);
            }

            fellBack = true;
            double fallbackSeconds = SetupSearchGlobalTimeLimitSeconds;
            return new SetupSearchBudget(fallbackSeconds, fallbackSeconds, fallbackSeconds);
        }
    }

    /// <summary>段内 Task 的预计算上下文（floor/deadline 全部冻结为原计划口径，保证段外消费者零重排）。</summary>
    private sealed class SegmentTaskInfo
    {
        public FinalTaskDraft Task = null!;
        public LogicalProductionDemand Demand = null!;
        public TimeSpan ProcessDuration;
        /// <summary>占用开始下界 = max(物料, 跨物料子件, 同PI连续份额, 段外Routing前序+Lag, 窗口起点, 段下界)</summary>
        public DateTime Floor;
        /// <summary>占用结束上界 = min(Routing后继原start-Lag, 跨物料父件原start-Lag, 同PI自由份额原start)；无消费者 = MaxValue</summary>
        public DateTime Deadline;
    }

    /// <summary>段序列模拟结果。</summary>
    private sealed record SegmentSimulation(
        bool Feasible,
        decimal TotalSetup,
        int NewDelayCount,          // 相对基线新增延期的 Task 数（Level 1/2 不恶化红线）
        double TotalDelayMinutes,   // 段内总延期分钟（不得高于基线）
        DateTime[] Ends,            // 按模拟顺序的占用结束时间
        decimal[] Setups,           // 按模拟顺序的 Setup 分钟
        SetupOptimizer.SetupOutcome[] Outcomes,   // SetupSource 填充：与 Setups 对齐的命中类型（序列优化回写用）
        decimal AnchorSetup,                      // 后锚点新 Setup（§15「段内最后→固定F」；无锚点=0）
        SetupOptimizer.SetupOutcome AnchorOutcome)  // SetupSource 填充：后锚点重算命中类型
    {
        public static readonly SegmentSimulation Infeasible =
            new(false, 0m, int.MaxValue, double.MaxValue, Array.Empty<DateTime>(), Array.Empty<decimal>(),
                Array.Empty<SetupOptimizer.SetupOutcome>(), 0m, SetupOptimizer.SetupOutcome.RuleMissing);
    }

    private static void OptimizeSetupSequences(
        List<FinalTaskDraft> tasks,
        DomainSolveRequest request,
        ConstraintContext constraints,
        CancellationToken cancellationToken = default)
    {
        // §17：白天 Candidate 局部优先，不做全天序列重排
        if (request.CandidateContext != null) return;
        // ── P1-02（0号位 2026-10-09《APS_V1_2_20261009.md》§三）：**撤销「全 Run 一票否决」** ──
        //   复审判词：Setup V1 要求在「**资源 × 连续生产窗口 × 固定锚点间可移动段**」做**有界局部**优化；
        //   别的资源上的倒排锚点**不应当然剥夺本资源独立 FORWARD 段**的优化机会；未排下、无 Task 的需求
        //   也不应禁止所有可行资源段优化。此前「任一非 FORWARD 需求 ⇒ 整 Run 返回」**超出冻结资源窗口范围**。
        //   整改：改**分段保护** —— 非 FORWARD 需求（JIT 倒排锚点）的 Task 一律并入 `immovable`
        //   ⇒ 它们成为**段边界锚点**（下方 `OptimizeSegment` 不跨锚点重排、锚点本身不动），
        //     本资源上的独立 FORWARD 段照常参与有界局部优化。判据与 `CompactGaps` 同源（`IsForwardDemand`）。
        // 计数口径 = **实际进入优化体**（有 ≥2 个 Task 可重排）；< 2 时无序列可优化 ⇒ 不计（不是「进入优化体」）。
        if (tasks.Count < 2) return;
        SolverDiagnostics.CountPhase5SetupOptimizationRun();

        // CompactGaps 可能已移动 Task（压实只维护自身占用图、未同步产品时间线）→
        // 从当前任务集合重建时间线，保证段首前产品查询基于最新位置。
        constraints.ProductTimeline = ResourceProductTimeline.FromTasks(tasks);

        var setupParams = request.StrategySnapshot.SolverStrategy.Setup;
        int searchBudget = setupParams.SetupSearchBudget > 0 ? setupParams.SetupSearchBudget : 500;
        int maxStaleTries = setupParams.SetupMaxNeighborhoodTries > 0 ? setupParams.SetupMaxNeighborhoodTries : 50;

        // R11（2026-10-29）：三档限时接线 —— 取自冻结 CandidateGuardrail（`NormalMs`/`SoftMs`/`LocalHardMs`）。
        //   配置缺失/非法不默默放成「无限」：回落 120s 单档并留痕。
        var searchTimeBudget = SetupSearchBudget.From(request, out bool budgetFellBack);
        if (budgetFellBack)
        {
            constraints.TraceNotes.Add(new SolveTraceNote
            {
                Key = "PHASE5_SETUP_TIME_BUDGET",
                ReasonCode = "PHASE5_GUARDRAIL_BUDGET_FALLBACK",
                Message = "冻结 CandidateGuardrail 三档限时缺失或非单调"
                          + $"（NormalMs={request.StrategySnapshot?.CandidateGuardrail?.NormalMs}、"
                          + $"SoftMs={request.StrategySnapshot?.CandidateGuardrail?.SoftMs}、"
                          + $"LocalHardMs={request.StrategySnapshot?.CandidateGuardrail?.LocalHardMs}；要求三者 >0 且 正常≤软≤硬）"
                          + $"⇒ Phase5 Setup 序列优化回落单档 {SetupSearchGlobalTimeLimitSeconds}s。"
                          + "只影响可选优化的搜索时长，不改变已排结果的硬合法性。",
                Level = "Warning"
            });
        }

        // 可重放：种子由 Run/版本派生（同一 Run 重放 → 同一搜索轨迹 → 同一结果）
        var rng = new DeterministicRandom(request.ScheduleRunId ?? request.PlanVersionId);
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        var immovable = PhaseFourLocalRepair.IdentifyImmovableTasks(request, tasks);

        // P1-02：非 FORWARD 需求（JIT 倒排锚点）整体登记为不可移动 ⇒ 作**段边界锚点**，绝不跨段重排 / 不前拉。
        //   （撤销全 Run 一票否决后，局部保护改由本行 + 既有「段按锚点切分」共同达成。）
        foreach (var t in tasks)
        {
            // NEW-P1-01：**逐 Task** 按批级方向判定（`ExecutionBatchDraftKey` → 需求级 → Run 级）。
            //   ⇒ 同一需求下 BACKWARD 批的 JIT 锚点被完整保护，FORWARD 批仍可参与优化。
            if (!IsForwardTask(t, request, constraints))
            {
                immovable.Add(t.FinalDraftId);
            }
        }

        var demandByKey = request.LogicalProductionDemands.ToDictionary(d => d.LogicalDemandKey);

        // 2026-10-28：与 `CompactGaps` 同一处置 —— 「自身取不到图、而校验方按批键/需求键取得到」的 Task
        //   其 Routing 前序 floor / 后继 deadline **不可评估** ⇒ 一律按不可移动处理（不猜路径、不越序）。
        foreach (var t in tasks)
        {
            if (constraints.TryGetRoutingGraph(t.MaterialId, t.RouteCode, t.PathId, out _))
            {
                continue;
            }

            if (demandByKey.TryGetValue(t.SourceDraftId, out var ownDemand) &&
                TryGetGraphForBatch(constraints, t.ExecutionBatchDraftKey, ownDemand, out _))
            {
                immovable.Add(t.FinalDraftId);
            }
        }

        var occupancy = PhaseFourLocalRepair.BuildResourceOccupancy(tasks, constraints);
        // P1-02 性能加固：段预计算的 deadline/floor 查询走三重索引（消除每 Task 全表扫描）
        var index = TaskIndex.Build(tasks, demandByKey);
        var completionByDemand = tasks
            .GroupBy(t => t.SourceDraftId)
            .ToDictionary(g => g.Key, g => g.Max(t => t.PlannedEndTime));

        // 跨物料 子→父 反向索引（deadline 用）
        var parentsByChild = new Dictionary<string, List<string>>();
        foreach (var kvp in constraints.CrossMaterialParentToChildren)
        {
            foreach (var child in kvp.Value)
            {
                if (!parentsByChild.TryGetValue(child, out var list))
                    parentsByChild[child] = list = new List<string>();
                list.Add(kvp.Key);
            }
        }

        foreach (var resourceGroup in tasks.GroupBy(t => t.ResourceId).ToList())
        {
            // R11-2：资源组边界检查（本循环是 Phase5 Setup 序列优化最外层，单组可有上千 Task）
            cancellationToken.ThrowIfCancellationRequested();

            // 非资源工序 Task（ResourceId=NULL，不占资源）无资源日历、无 Setup 序列语义 → 整组跳过（保守：不动其时间）
            if (resourceGroup.Key is not int resourceId) continue;
            if (!constraints.ResourceCalendars.TryGetValue(resourceId, out var calendar)) continue;

            // 生产日窗口（0号位 Q1 裁决：最大连续可用生产窗口；窗口只是搜索边界，不重置产品状态）
            var windows = SetupOptimizer.BuildProductionWindows(
                calendar.Select(w => (w.Start, w.End, true)));

            var resTasks = resourceGroup
                .OrderBy(t => t.PlannedStartTime - TimeSpan.FromMinutes((double)t.SetupTime))
                .ToList();

            foreach (var window in windows)
            {
                // R11（2026-10-29）：窗口循环也做取消检查 —— 单资源可有多个生产窗口，
                //   此前只有资源组边界（上方）与段内循环（OptimizeSegment）两处检查点。
                cancellationToken.ThrowIfCancellationRequested();
                // R11 三档限时 ①（正常预算）：用尽后**不再开新的生产窗口/新段**；已在搜索中的段由
                //   `OptimizeSegment` 按软超时/局部硬上限自行收尾 —— 不会把半成品段丢下（该段 best 始终完整硬合法）。
                if (stopwatch.Elapsed.TotalSeconds > searchTimeBudget.NormalSeconds) return;

                var windowTasks = resTasks.Where(t =>
                {
                    var occStart = t.PlannedStartTime - TimeSpan.FromMinutes((double)t.SetupTime);
                    return occStart < window.End && t.PlannedEndTime > window.Start;
                }).ToList();
                if (windowTasks.Count < 2) continue;

                // §15：固定锚点（已执行/Frozen/Firm/其它不可移动）切割可移动段，不跨锚点重排
                FinalTaskDraft? prevAnchor = null;
                var current = new List<FinalTaskDraft>();
                foreach (var t in windowTasks)
                {
                    if (immovable.Contains(t.FinalDraftId))
                    {
                        if (current.Count >= 2)
                            OptimizeSegment(current, prevAnchor, t, window, resourceId, tasks, request,
                                constraints, demandByKey, completionByDemand, parentsByChild, occupancy, index,
                                searchBudget, maxStaleTries, searchTimeBudget, rng, stopwatch, cancellationToken);
                        current = new List<FinalTaskDraft>();
                        prevAnchor = t;
                    }
                    else
                    {
                        current.Add(t);
                    }
                }
                if (current.Count >= 2)
                    OptimizeSegment(current, prevAnchor, null, window, resourceId, tasks, request,
                        constraints, demandByKey, completionByDemand, parentsByChild, occupancy, index,
                        searchBudget, maxStaleTries, searchTimeBudget, rng, stopwatch, cancellationToken);
            }
        }
    }

    private static void OptimizeSegment(
        List<FinalTaskDraft> segment,
        FinalTaskDraft? prevAnchor,
        FinalTaskDraft? nextAnchor,
        (DateTime Start, DateTime End) window,
        int resourceId,
        List<FinalTaskDraft> tasks,
        DomainSolveRequest request,
        ConstraintContext constraints,
        Dictionary<string, LogicalProductionDemand> demandByKey,
        Dictionary<string, DateTime> completionByDemand,
        Dictionary<string, List<string>> parentsByChild,
        Dictionary<int, List<TimeWindow>> occupancy,
        TaskIndex index,
        int searchBudget,
        int maxStaleTries,
        SetupSearchBudget searchTimeBudget,
        DeterministicRandom rng,
        System.Diagnostics.Stopwatch stopwatch,
        CancellationToken cancellationToken = default)
    {
        // R11-2：段内搜索是本 Phase 最贵的循环（邻域枚举 + 全段重仿真），逐个候选前检查一次。
        cancellationToken.ThrowIfCancellationRequested();
        var segmentIds = segment.Select(t => t.FinalDraftId).ToHashSet();

        // 0号位 v1.5：时间未定/`SH_LINKED` 切片的时点 = 子件已排 Task 完工 + 跨物料 Lag
        DateTime TaskDerivedFloorForSegment(string demandKey)
        {
            if (!constraints.CrossMaterialParentToChildren.TryGetValue(demandKey, out var children)
                || children.Count == 0)
            {
                return default;
            }
            var floor = default(DateTime);
            foreach (var childKey in children)
            {
                if (!completionByDemand.TryGetValue(childKey, out var childEnd)) continue;
                if (constraints.CrossMaterialLagMinutes.TryGetValue((demandKey, childKey), out var lagMinutes))
                    childEnd = childEnd.AddMinutes((double)lagMinutes);
                if (childEnd > floor) floor = childEnd;
            }
            return floor;
        }

        // P1-02 验收观测（0号位 2026-10-09《APS_V1_2_20261009.md》§五.5）：本段**确实进入**有界局部优化体。
        //   段由调用方保证「≥2 个 Task 且全部可移动（不含锚点）」⇒ 混合方向下 FORWARD 独立段可达此处；
        //   BACKWARD/MIXED 需求整体在 `immovable` 内 ⇒ 只会作**锚点**切分，不会形成本调用。纯观测，不参与判定。
        SolverDiagnostics.CountPhase5SetupSegmentOptimized();
        var segmentLowerBound = prevAnchor != null ? prevAnchor.PlannedEndTime : window.Start;

        // ── 预计算段内 Task 的 floor/deadline（全部冻结为原计划口径）──
        var infos = new List<SegmentTaskInfo>(segment.Count);
        // 供给不足**不静默**（0号位 2026-10-26 P0 ③）：旧实现只把 floor 压回原位，
        //   等于「这一段因为缺料不许前移」，但结果上和无约束、无空档完全同形。需求级去重。
        var materialShortReported = new HashSet<string>(StringComparer.Ordinal);
        foreach (var task in segment)
        {
            if (!demandByKey.TryGetValue(task.SourceDraftId, out var demand)) return;  // 追溯不到需求 → 保守不优化该段

            var taskOccStart = task.PlannedStartTime - TimeSpan.FromMinutes((double)task.SetupTime);

            // floor：物料（不足则不早于原位）
            var floor = PhaseFourLocalRepair.GetMaterialEarliestTime(
                demand.AllocationSequence, demand.NetOutputQty, constraints, request.PlanningStart, out var sufficient,
                TaskDerivedFloorForSegment(demand.LogicalDemandKey));
            if (!sufficient)
            {
                floor = taskOccStart;   // 缺料 ⇒ 本段该 Task 不早于原位（行为不变，只补留痕）
                if (materialShortReported.Add(task.SourceDraftId))
                {
                    constraints.TraceNotes.Add(new SolveTraceNote
                    {
                        Key = task.SourceDraftId,
                        ReasonCode = "PHASE5_MATERIAL_INSUFFICIENT_FLOOR",
                        Message = $"需求 `{task.SourceDraftId}`（物料 {demand.MaterialId}，"
                                  + $"AllocationSequence {demand.AllocationSequence}）"
                                  + $"供给累计量不足 `NetOutputQty={demand.NetOutputQty}` "
                                  + "⇒ 本段换型序列优化的 floor **被压回原位**（该 Task 不许前移）。"
                                  + "这是「缺料不许前移」，不是「本来就没有前移空间」。",
                        Level = "Warning"
                    });
                }
            }

            // floor：跨物料子件完成（子件未排则不早于原位）
            var crossFloor = PhaseFourLocalRepair.GetDynamicMaterialFloor(
                task.SourceDraftId, constraints, completionByDemand, out var childUnavailable);
            if (childUnavailable) crossFloor = taskOccStart;
            if (crossFloor > floor) floor = crossFloor;

            // floor：同 PI 连续份额完成（P0-08，原位置口径；索引直达）
            if (!demand.IsContinuation && !string.IsNullOrEmpty(demand.ProductionInstructionNo) &&
                index.ContinuationByPi.TryGetValue(demand.ProductionInstructionNo!, out var contTasks))
            {
                foreach (var contTask in contTasks)
                {
                    if (segmentIds.Contains(contTask.FinalDraftId)) continue;
                    if (contTask.SourceDraftId == task.SourceDraftId) continue;
                    if (contTask.PlannedEndTime > floor) floor = contTask.PlannedEndTime;
                }
            }

            // floor：段外 Routing 前序（段内前序由模拟链处理）
            // 0号位 2026-09-29 裁决 §5.3：节点身份 = (StageCode, OperationCode)
            var taskNodeKey = OperationNodeKey.Of(task.StageCode, task.OperationCode);
            // 2026-10-28：与 `CompactGaps` 同一处置 —— 取不到**自身**路径身份的图，**不猜**（Q-3 红线），
            //   且**不得**当作「无前序、可自由前拉」；本 Task 直接不参与段内重排（见上方 graph 为 null 的提前返回）。
            RoutingGraph? graph = null;
            constraints.TryGetRoutingGraph(task.MaterialId, task.RouteCode, task.PathId, out graph);
            if (graph != null && graph.Dependencies.TryGetValue(taskNodeKey, out var preds) &&
                index.BySource.TryGetValue(task.SourceDraftId, out var sameTasks))
            {
                foreach (var pred in preds)
                {
                    foreach (var predTask in sameTasks)
                    {
                        if (predTask.StageCode != pred.From.StageCode) continue;
                        if (predTask.OperationCode != pred.From.OperationCode) continue;
                        if (segmentIds.Contains(predTask.FinalDraftId)) continue;
                        var predEnd = predTask.PlannedEndTime.AddMinutes((double)pred.LagTime);

                        // R09-③（2026-10-29）：与 `CompactGaps` 同一条下界 —— 段外跨 Stage 前序也要吃中间提前期。
                        predEnd = RoutelessLeadTimePolicy.Advance(
                            constraints.Request, constraints, demand, pred.From.StageCode, task.StageCode, predEnd);

                        if (predEnd > floor) floor = predEnd;
                    }
                }
            }

            // ── 2026-12-16 D1-a 第二步：链首无 OP 段提前期（与 `CompactGaps` 同一条下界）──
            //   段内重排同样会前移 Task；首工序无 Routing 前序 ⇒ 上方 `Advance`（中间段）走不到，
            //   必须显式补链首 LT，否则段优化把 Phase2 让出的前置时间吃回去。同一份 `AdvanceHead`。
            var headFloorSeg = RoutelessLeadTimePolicy.AdvanceHead(
                request, constraints, demand, task.StageCode, request.PlanningStart);
            if (headFloorSeg > floor) floor = headFloorSeg;

            if (segmentLowerBound > floor) floor = segmentLowerBound;
            if (window.Start > floor) floor = window.Start;

            // deadline：所有以本 Task 为 floor 源的段外消费者（原位置口径 → 段外零重排即安全；索引直达）
            var deadline = DateTime.MaxValue;
            if (graph != null && index.BySource.TryGetValue(task.SourceDraftId, out var sameTasksForSucc))
            {
                foreach (var kvp in graph.Dependencies)
                {
                    foreach (var dep in kvp.Value.Where(d => d.From == taskNodeKey))
                    {
                        foreach (var succTask in sameTasksForSucc)
                        {
                            if (succTask.StageCode != kvp.Key.StageCode) continue;
                            if (succTask.OperationCode != kvp.Key.OperationCode) continue;
                            if (segmentIds.Contains(succTask.FinalDraftId)) continue;
                            var latest = succTask.PlannedStartTime.AddMinutes(-(double)dep.LagTime);

                            // R09-③（2026-10-29）：上界方向同样要让出中间提前期，否则段内重排会把它吃掉。
                            latest = RoutelessLeadTimePolicy.Retreat(
                                constraints.Request, constraints, demand, task.StageCode, kvp.Key.StageCode, latest);

                            if (latest < deadline) deadline = latest;
                        }
                    }
                }
            }
            if (parentsByChild.TryGetValue(task.SourceDraftId, out var parents))
            {
                foreach (var parentKey in parents)
                {
                    constraints.CrossMaterialLagMinutes.TryGetValue((parentKey, task.SourceDraftId), out var crossLag);
                    if (!index.BySource.TryGetValue(parentKey, out var parentTasks)) continue;
                    foreach (var parentTask in parentTasks)
                    {
                        if (segmentIds.Contains(parentTask.FinalDraftId)) continue;
                        var latest = parentTask.PlannedStartTime.AddMinutes(-(double)crossLag);
                        if (latest < deadline) deadline = latest;
                    }
                }
            }
            if (demand.IsContinuation && !string.IsNullOrEmpty(demand.ProductionInstructionNo) &&
                index.FreeByPi.TryGetValue(demand.ProductionInstructionNo!, out var freeTasks))
            {
                foreach (var freeTask in freeTasks)
                {
                    if (segmentIds.Contains(freeTask.FinalDraftId)) continue;
                    if (freeTask.SourceDraftId == task.SourceDraftId) continue;
                    if (freeTask.PlannedStartTime < deadline) deadline = freeTask.PlannedStartTime;
                }
            }

            infos.Add(new SegmentTaskInfo
            {
                Task = task,
                Demand = demand,
                // Duration-1 收尾（2026-10-29 PV195 跨窗后修正）：段内「加工时长」取**墙钟跨度** `End − Start`。
                //   · 单窗：`End − Start` **恒等于**有效加工 ⇒ 与旧式（取 `EffectiveProcessMinutes`）**逐位相同**，
                //     `null`（锁定继承 Task）本来就走这条算式 ⇒ 零行为变化；
                //   · 跨窗：`End − Start` 含窗间非工作空档，段内重仿真必须按它推进占用（`end = occStart + setup + ProcessDuration`），
                //     否则会把跨窗 Task 压成一段连续加工 —— 实测（2026-10-29）旧式把 08:00~23:00 写成 08:00~18:00，
                //     占用图与 Task 时间同时错。
                //   ⚠ 别把本处与 `CompactGaps` 里的占用槽长混为一谈：那里 `(End−Start) + setup` 是**占用**口径，同样按墙钟。
                ProcessDuration = task.PlannedEndTime - task.PlannedStartTime,
                Floor = floor,
                Deadline = deadline
            });
        }

        // ── 摘除段内 Task + 后锚点的时间线登记，取段首前产品（跨窗口可追溯，§14.3 窗口不重置产品状态）──
        foreach (var info in infos)
            constraints.ProductTimeline.Remove(resourceId, info.Task.PlannedEndTime, info.Task.MaterialId);
        if (nextAnchor != null)
            constraints.ProductTimeline.Remove(resourceId, nextAnchor.PlannedEndTime, nextAnchor.MaterialId);

        var firstPrevProduct = constraints.ProductTimeline.GetPrevMaterial(resourceId, segmentLowerBound);

        // 重登记辅助（拒绝/结束时按给定位置放回）
        void RestoreTimeline(List<SegmentTaskInfo> order, DateTime[]? ends, decimal anchorSetup)
        {
            for (int i = 0; i < order.Count; i++)
            {
                var end = ends != null ? ends[i] : order[i].Task.PlannedEndTime;
                constraints.ProductTimeline.Place(resourceId, end, order[i].Task.MaterialId);
            }
            if (nextAnchor != null)
                constraints.ProductTimeline.Place(resourceId, nextAnchor.PlannedEndTime, nextAnchor.MaterialId);
        }

        // ── 基线模拟（原顺序必须可行，否则数据噪声/口径偏差 → 保守跳过该段）──
        var baseSim = SimulateSegment(infos, resourceId, nextAnchor, window.End, constraints,
            segmentLowerBound, firstPrevProduct, null);
        if (!baseSim.Feasible)
        {
            RestoreTimeline(infos, null, 0m);
            return;
        }

        var baselineEnds = new Dictionary<string, DateTime>();
        for (int i = 0; i < infos.Count; i++)
            baselineEnds[infos[i].Task.FinalDraftId] = baseSim.Ends[i];

        // ── 有界邻域搜索（§14.2：swap/insertion，不枚举全排列；预算/停滞双上限 + 全局时钟守护）──
        var bestOrder = infos;
        var bestSim = baseSim;
        int tries = 0, stale = 0;
        while (tries < searchBudget && stale < maxStaleTries)
        {
            // R11-2：搜索主循环检查点（每次迭代都要重仿真整段，是这个 Phase 最贵的一步）
            cancellationToken.ThrowIfCancellationRequested();

            // R11 三档限时 ②③：软超时后停止当前段的邻域枚举；局部硬上限立即收手。
            //   两者都只**停止搜索**，不改变已有 best —— `bestOrder`/`bestSim` 初值就是本段基线，
            //   且候选必须「不新增延期 + 总延期不升 + Setup 严格下降」才被接受 ⇒ 停在这里的返回值永远完整硬合法。
            var elapsedSeconds = stopwatch.Elapsed.TotalSeconds;
            if (elapsedSeconds >= searchTimeBudget.LocalHardSeconds) break;
            if (elapsedSeconds >= searchTimeBudget.SoftSeconds) break;

            tries++;
            var candidate = new List<SegmentTaskInfo>(bestOrder);

            if (rng.Next(2) == 0)
            {
                // swap 相邻性无关的任意两件
                int a = rng.Next(candidate.Count), b = rng.Next(candidate.Count);
                if (a == b) { stale++; continue; }
                (candidate[a], candidate[b]) = (candidate[b], candidate[a]);
            }
            else
            {
                // insertion：取一件插到另一位置
                int a = rng.Next(candidate.Count);
                var item = candidate[a];
                candidate.RemoveAt(a);
                int pos = rng.Next(candidate.Count + 1);
                candidate.Insert(pos, item);
            }

            if (candidate.SequenceEqual(bestOrder, ReferenceEqualityComparer.Instance)) { stale++; continue; }

            var sim = SimulateSegment(candidate, resourceId, nextAnchor, window.End, constraints,
                segmentLowerBound, firstPrevProduct, baselineEnds);

            // §16 第六步：硬约束全过 + 不新增延期 + 总延期不升 + Setup 严格下降才接受（同等情况保持稳定）
            if (sim.Feasible &&
                sim.NewDelayCount == 0 &&
                sim.TotalDelayMinutes <= baseSim.TotalDelayMinutes + 1e-9 &&
                sim.TotalSetup < bestSim.TotalSetup)
            {
                bestOrder = candidate;
                bestSim = sim;
                stale = 0;
            }
            else
            {
                stale++;
            }
        }

        // ── 回写：序列变化或锚点 Setup 变化才动（稳定性红线）──
        bool orderChanged = !bestOrder.SequenceEqual(infos, ReferenceEqualityComparer.Instance);
        bool anchorSetupChanged = nextAnchor != null && bestSim.AnchorSetup != nextAnchor.SetupTime;

        if (!orderChanged && !anchorSetupChanged)
        {
            RestoreTimeline(infos, null, 0m);
            return;
        }

        if (occupancy.TryGetValue(resourceId, out var windows))
        {
            foreach (var info in infos)
            {
                var oldOccStart = info.Task.PlannedStartTime - TimeSpan.FromMinutes((double)info.Task.SetupTime);
                windows.RemoveAll(w => w.Start == oldOccStart && w.End == info.Task.PlannedEndTime);
            }
            if (nextAnchor != null)
            {
                var anchorOccStart = nextAnchor.PlannedStartTime - TimeSpan.FromMinutes((double)nextAnchor.SetupTime);
                windows.RemoveAll(w => w.Start == anchorOccStart && w.End == nextAnchor.PlannedEndTime);
            }
        }

        for (int i = 0; i < bestOrder.Count; i++)
        {
            var info = bestOrder[i];
            var newEnd = bestSim.Ends[i];
            var newSetup = bestSim.Setups[i];
            var newStart = newEnd - info.ProcessDuration;          // 加工开始
            var occStart = newStart - TimeSpan.FromMinutes((double)newSetup);

            var idx = tasks.IndexOf(info.Task);
            if (idx >= 0)
            {
                var rebuilt = WithSetupAndTimes(info.Task, newStart, newEnd, newSetup,
                    SetupOptimizer.SetupOutcomeToSource(bestSim.Outcomes[i]));   // SetupSource 填充：段内命中类型
                tasks[idx] = rebuilt;
                index.Replace(info.Task, rebuilt);   // 索引同步（后续段/窗口读到新位置）
            }

            if (occupancy.TryGetValue(resourceId, out var w))
                w.Add(new TimeWindow(occStart, newEnd));
            constraints.ProductTimeline.Place(resourceId, newEnd, info.Task.MaterialId);
        }

        if (nextAnchor != null)
        {
            // §11.1/§15：锚点位置不动，但前产品变化 → Setup 重算回写（占用起点随之变化）
            var rebuiltAnchor = WithSetupAndTimes(nextAnchor, nextAnchor.PlannedStartTime, nextAnchor.PlannedEndTime, bestSim.AnchorSetup,
                SetupOptimizer.SetupOutcomeToSource(bestSim.AnchorOutcome));   // SetupSource 填充：锚点重算命中类型
            var anchorIdx = tasks.IndexOf(nextAnchor);
            if (anchorIdx >= 0) tasks[anchorIdx] = rebuiltAnchor;
            index.Replace(nextAnchor, rebuiltAnchor);

            var newAnchorOccStart = nextAnchor.PlannedStartTime - TimeSpan.FromMinutes((double)bestSim.AnchorSetup);
            if (occupancy.TryGetValue(resourceId, out var w))
                w.Add(new TimeWindow(newAnchorOccStart, nextAnchor.PlannedEndTime));
            constraints.ProductTimeline.Place(resourceId, nextAnchor.PlannedEndTime, nextAnchor.MaterialId);
        }
    }

    /// <summary>
    /// 段序列前向模拟：按给定顺序在 [Floor, Deadline] 与日历窗内紧致放置，逐件解析 Setup（前产品=序列邻接）。
    /// baselineEnds=null 表示基线运行（记录绝对延期）；否则统计「新增延期」数（相对基线）。
    /// </summary>
    private static SegmentSimulation SimulateSegment(
        List<SegmentTaskInfo> order,
        int resourceId,
        FinalTaskDraft? nextAnchor,
        DateTime windowEnd,
        ConstraintContext constraints,
        DateTime segmentLowerBound,
        int? firstPrevProduct,
        Dictionary<string, DateTime>? baselineEnds)
    {
        int n = order.Count;
        var ends = new DateTime[n];
        var setups = new decimal[n];
        var outcomes = new SetupOptimizer.SetupOutcome[n];   // SetupSource 填充：与 setups 对齐的命中类型
        decimal totalSetup = 0m;
        int newDelayCount = 0;
        double totalDelayMinutes = 0;

        int? prevProduct = firstPrevProduct;
        var prevOccEnd = segmentLowerBound;
        // 0号位 2026-09-29 裁决 §5.3：段内键同样升维 —— 原 (SourceDraftId, OperationCode) 在
        // 同码跨 Stage 时会把两个 Stage 的同名工序当成同一节点（局部字典，编译器不报错 ⇒ 「半升级」陷阱）。
        var simEndsByKey = new Dictionary<(string SourceDraftId, string StageCode, string OperationCode), DateTime>();   // 段内依赖链
        var segmentKeys = order.Select(x => (x.Task.SourceDraftId, x.Task.StageCode, x.Task.OperationCode)).ToHashSet();

        for (int i = 0; i < n; i++)
        {
            var info = order[i];

            var setupRes = SetupOptimizer.ResolveSetupCore(
                info.Task.OperationCode,
                SetupOptimizer.LookupDepartment(constraints.DepartmentByMaterialStage, info.Task.MaterialId, info.Task.StageCode),
                info.Task.StageCode, resourceId, prevProduct, info.Task.MaterialId,
                constraints.SetupExactRules, constraints.SetupDefaultRules);
            var setup = setupRes.SetupMinutes;

            var occStart = info.Floor > prevOccEnd ? info.Floor : prevOccEnd;

            // 段内 Routing 前序链：前序在段内必须位于序列更早处（否则违反工艺顺序 → 不可行）
            // 0号位 2026-09-29 裁决 §5.3：节点身份 = (StageCode, OperationCode)
            if (constraints.TryGetRoutingGraph(
                    info.Task.MaterialId, info.Task.RouteCode, info.Task.PathId, out var graph) &&
                graph.Dependencies.TryGetValue(
                    OperationNodeKey.Of(info.Task.StageCode, info.Task.OperationCode), out var preds))
            {
                foreach (var pred in preds)
                {
                    var key = (info.Task.SourceDraftId, pred.From.StageCode, pred.From.OperationCode);
                    if (simEndsByKey.TryGetValue(key, out var predEnd))
                    {
                        var floorFromPred = predEnd.AddMinutes((double)pred.LagTime);
                        if (floorFromPred > occStart) occStart = floorFromPred;
                    }
                    else if (segmentKeys.Contains(key))
                    {
                        return SegmentSimulation.Infeasible;   // 前序被排到了后面 → 工艺顺序破坏
                    }
                }
            }

            var procStart = occStart.AddMinutes((double)setup);
            var end = procStart + info.ProcessDuration;

            // 硬界：日历窗口末端 / 自身 deadline（下游消费者原位置）
            if (end > windowEnd || end > info.Deadline)
                return SegmentSimulation.Infeasible;

            ends[i] = end;
            setups[i] = setup;
            outcomes[i] = setupRes.Outcome;   // SetupSource 填充：记录命中类型（回写时映射为大写 5 值）
            totalSetup += setup;
            simEndsByKey[(info.Task.SourceDraftId, info.Task.StageCode, info.Task.OperationCode)] = end;

            // 延期检查（Level 1/2 不恶化；M5 第一批：覆盖交期口径）
            // 判定期上界：客户 DATE ⇒ 交期日整天算按期（0号位 2026-10-31 v3.0:18）。见 `EffectiveDueJudgementBound`。
            var due = constraints.EffectiveDueJudgementBound(info.Demand);
            if (end > due)
            {
                totalDelayMinutes += (end - due).TotalMinutes;
                if (baselineEnds != null &&
                    baselineEnds.TryGetValue(info.Task.FinalDraftId, out var baseEnd) &&
                    baseEnd <= due)
                {
                    newDelayCount++;
                }
            }

            prevProduct = info.Task.MaterialId;
            prevOccEnd = end;
        }

        // §15：后锚点 Setup 随段末产品重算（位置不动，占用起点前伸不得被段尾侵入）
        decimal anchorSetup = 0m;
        SetupOptimizer.SetupOutcome anchorOutcome = SetupOptimizer.SetupOutcome.RuleMissing;   // SetupSource 填充：默认值
        if (nextAnchor != null)
        {
            var anchorRes = SetupOptimizer.ResolveSetupCore(
                nextAnchor.OperationCode,
                SetupOptimizer.LookupDepartment(constraints.DepartmentByMaterialStage, nextAnchor.MaterialId, nextAnchor.StageCode),
                nextAnchor.StageCode, resourceId, prevProduct, nextAnchor.MaterialId,
                constraints.SetupExactRules, constraints.SetupDefaultRules);
            anchorSetup = anchorRes.SetupMinutes;
            anchorOutcome = anchorRes.Outcome;   // SetupSource 填充：记录锚点重算命中类型
            totalSetup += anchorSetup;

            var anchorOccStart = nextAnchor.PlannedStartTime - TimeSpan.FromMinutes((double)anchorSetup);
            if (prevOccEnd > anchorOccStart)
                return SegmentSimulation.Infeasible;
        }

        return new SegmentSimulation(true, totalSetup, newDelayCount, totalDelayMinutes, ends, setups, outcomes, anchorSetup, anchorOutcome);
    }

    /// <summary>
    /// 2026-11-30：**跨物料时序最终一致性校正**（Phase5 入口，求解内）。
    ///
    /// <para><b>为什么必须有</b>：`demandCompletion` 是「本需求自己排完那一刻」的快照。Phase4 修复他人时
    /// 会把共享 Stage 批挪到更晚时隙，顺带把**第三方需求**的 Task 后移；其父件早在 Phase2 已按旧完工
    /// 时间排定 ⇒ Phase5 硬校验报 `DEPORD` 并整域归零（实测 476,861 Task 中仅 1 条边违例，却让整域 0 任务）。</para>
    ///
    /// <para><b>口径</b>：冻结《1号位有限产能排程开发实施包 v1.0》§18.1「硬资源互斥被内部算法破坏」＝技术失败；
    /// §18.2「材料太晚」才是业务不可满足。本例属我方算法缺陷 ⇒ 必须让硬约束真正成立
    /// （0号位 20261124 §C：下界须在调度中实际约束父件），不得把技术失败伪装成业务结果。</para>
    ///
    /// <para><b>只改 Task 时间</b>：不动数量/份额/未排判定/原因码，不增删 Task。</para>
    /// </summary>
    /// <summary>跨物料校正的父件后移次数上限（防畸形输入导致无界运行）。</summary>
    internal const int MaxCrossMaterialRepairs = 2000;

    /// <summary>证据等级 → 人可读（2026-12-02，I-07；只翻译，不改判定）。</summary>
    private static string DescribeEvidenceLevel(string level) => level switch
    {
        Phase2BlockEvidence.FactInput => "FACT_INPUT（输入载荷直接可证）",
        Phase2BlockEvidence.FactCalendar => "FACT_CALENDAR（真实日历可证）",
        Phase2BlockEvidence.FactOccupancy => "FACT_OCCUPANCY（本 Run 占用可证）",
        Phase2BlockEvidence.Technique => "TECHNIQUE（技术未求解，不等于业务不可行）",
        _ => "UNKNOWN（缺证，不得猜）"
    };

    /// <summary>结构化根因摘要（附在 `reasonDetail` 尾部，供 2号位 分类转存）。</summary>
    private static string DescribePhase2Evidence(Phase2BlockDiagnostic d)
        => $"[根因={d.RootCauseCode}|第一拒绝={d.FirstRejectionCode}|证据={d.EvidenceLevel}"
           + (string.IsNullOrEmpty(d.CascadeSourceDemandKey) ? string.Empty : $"|级联={d.CascadeSourceDemandKey}")
           + (d.BudgetExhausted ? "|预算退出" : string.Empty)
           + "]";

    /// <summary>
    /// 0号位 v2.16 §3：为每条 `(父,子)` 边算「必要量阈值达成时点 + 适用 LT」。
    /// 同一子件的多个父件按 **DemandSequence** 顺序消费（与 P2/P4 的处理顺序同源）；
    /// 台账不足 / 多边歧义 ⇒ 不产出该边（调用方回落 max(子件完工)+lag）。
    /// </summary>
    private static Dictionary<(string Parent, string Child), DateTime> ComputeLedgerReadyTimes(
        DomainSolveRequest request,
        List<FinalTaskDraft> tasks,
        ConstraintContext constraints,
        // 0号位 v2.23 §2.2：把「已知不足」与「不可判」分开上报（只上报，不改判）。
        //   仅在最终硬校验那一次开启，避免修复与校验各记一遍。
        bool reportSupplyGaps = false,
        // 0号位 v2.24 §2.2（2026-12-08）：**合法已落批的原始需求份额**（需求键 → 已落份额）。
        //   必要量必须由它独立推导，不能只信台账已提交量 —— 否则「已落 50/账 20」会按 20 通过。
        IReadOnlyDictionary<string, decimal>? landedOriginalShareByDemand = null)
        => ComputeLedgerReadyTimes(
            request, tasks, constraints, reportSupplyGaps, landedOriginalShareByDemand, out _, out _, out _, out _);

    /// <summary>
    /// 同上，并带出「**账口径不可证**」的子件集合（0号位 v2.29 §2.4：
    /// `RepairCrossMaterialInversions` 在 ATS 生成前若拿不到可证明必要份额 ⇒ **不做不安全移动**）。
    /// 这里只把「错账 / 边身份未知 / 时间未知」入集；「真实无账」仍走合法连续前缀，不入集。
    /// </summary>
    private static Dictionary<(string Parent, string Child), DateTime> ComputeLedgerReadyTimes(
        DomainSolveRequest request,
        List<FinalTaskDraft> tasks,
        ConstraintContext constraints,
        out IReadOnlySet<string> refusedChildren)
        => ComputeLedgerReadyTimes(
            request, tasks, constraints, false, null, out _, out refusedChildren, out _, out _);

    /// <summary>
    /// 同上，并带出「已知不足」的边（0号位 v2.24 §2.2 反例③：**已知不足不得静默放行**）。
    /// </summary>
    private static Dictionary<(string Parent, string Child), DateTime> ComputeLedgerReadyTimes(
        DomainSolveRequest request,
        List<FinalTaskDraft> tasks,
        ConstraintContext constraints,
        bool reportSupplyGaps,
        IReadOnlyDictionary<string, decimal>? landedOriginalShareByDemand,
        out List<(string Parent, string Child, decimal Required, decimal Available)> knownInsufficientOut)
        => ComputeLedgerReadyTimes(
            request, tasks, constraints, reportSupplyGaps, landedOriginalShareByDemand,
            out knownInsufficientOut, out _, out _, out _);

    /// <summary>
    /// 最内层实现：同时带出「已知不足」的边与「**账口径不可证**」的子件集合。
    /// </summary>
    private static Dictionary<(string Parent, string Child), DateTime> ComputeLedgerReadyTimes(
        DomainSolveRequest request,
        List<FinalTaskDraft> tasks,
        ConstraintContext constraints,
        bool reportSupplyGaps,
        IReadOnlyDictionary<string, decimal>? landedOriginalShareByDemand,
        out List<(string Parent, string Child, decimal Required, decimal Available)> knownInsufficientOut,
        out IReadOnlySet<string> refusedChildrenOut,
        out IReadOnlySet<string> hardBlockedChildrenOut,
        out IReadOnlySet<(string Parent, string Child)> hardBlockedPairsOut)
    {
        var refusedChildren = new HashSet<string>(StringComparer.Ordinal);
        refusedChildrenOut = refusedChildren;

        var hardBlockedPairs = new HashSet<(string Parent, string Child)>();
        hardBlockedPairsOut = hardBlockedPairs;

        // 2026-12-12（0号位 v1.9 I-2）：最终硬闸只拦**错账 / 边身份未知**两类；
        //   `EmptyTimeline`（时间未知）按既冻保守未证口径保留，不因本闸误拦纯 LT 等合法流。
        var hardBlockedChildren = new HashSet<string>(StringComparer.Ordinal);
        hardBlockedChildrenOut = hardBlockedChildren;
        var ready = new Dictionary<(string, string), DateTime>();
        knownInsufficientOut = new List<(string, string, decimal, decimal)>();
        if (constraints.CrossMaterialEdges.Count == 0) return ready;

        var orderByDemand = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var d in request.LogicalProductionDemands)
        {
            if (d?.LogicalDemandKey is string key) orderByDemand[key] = d.DemandSequence;
        }
        long Order(string key) => orderByDemand.TryGetValue(key, out var v) ? v : long.MaxValue;

        // 0号位 v2.23 §2.3：**一次建索引**，避免每个 child 扫全字典 / 每事件 × 每父件内循环。
        //   台账在本方法内只读，故索引生命周期 = 本次调用。
        var ledgerIndex = SharedSupplyLedger.SupplyLedgerIndex.Build(constraints);

        // ── 2026-12-10（真实域 40+ 分钟实测）：**一次建索引**，避免逐子件扫全量需求/任务/血缘 ──
        //   原实现每 child 调 `BuildTimelineForDemand`，其内部要做三次线性扫描：
        //     `LogicalProductionDemands.FirstOrDefault`（151,720）、全体 `AllocationLineage`、
        //     `tasks.Where(SourceDraftId == child)`（517,313）⇒ 子件数 × 66 万次。
        var lpdIndex = new Dictionary<string, LogicalProductionDemand>(StringComparer.Ordinal);
        foreach (var d in request.LogicalProductionDemands)
        {
            if (d?.LogicalDemandKey is string k) lpdIndex[k] = d;
        }

        var tasksBySource = new Dictionary<string, List<FinalTaskDraft>>(StringComparer.Ordinal);
        foreach (var t in tasks)
        {
            if (t?.SourceDraftId is not string src) continue;
            if (!tasksBySource.TryGetValue(src, out var list)) tasksBySource[src] = list = new List<FinalTaskDraft>();
            list.Add(t);
        }

        var lineageByDemandKey = new Dictionary<string, List<AllocationLineage>>(StringComparer.Ordinal);
        foreach (var row in request.AllocationLineage ?? Array.Empty<AllocationLineage>())
        {
            if (row?.DemandKey is not string dk) continue;
            if (!lineageByDemandKey.TryGetValue(dk, out var list)) lineageByDemandKey[dk] = list = new List<AllocationLineage>();
            list.Add(row);
        }

        // 0号位 v2.24 §2.2：把「已落份额」按线性 BOM 折算成每条边的**实际必要量**。
        //   公式抽到 `BuildLandedRequiredByEdge` —— 判定与失败报文必须同一份，
        //   否则「报文说的 required」与「实际拿来比的门槛」会分叉（v1.47 §2.2 强调的正是必要量的可核性）。
        var landedRequiredByEdge = BuildLandedRequiredByEdge(request, constraints, landedOriginalShareByDemand);

        // 0号位 v2.23 §2.2：跨 child 汇总「已知不足 / 不可判」边，最后只记**一条**诊断，避免刷屏。
        var knownInsufficient = new List<(string Parent, string Child, decimal Required, decimal Available)>();
        var undecidableTotal = 0;
        var ledgerMismatchTotal = 0;
        // 0号位 v2.29 §2.4：拒绝回退前缀的 child 数，**按类别分开计数**（失败诊断必须同源且可辨）。
        var refusedLedgerMismatch = 0;
        var refusedAmbiguousEdge = 0;
        var refusedEmptyTimeline = 0;

        foreach (var group in constraints.CrossMaterialEdges.GroupBy(kv => kv.Key.Child, StringComparer.Ordinal))
        {
            var childKey = group.Key;
            var parents = group
                .Select(kv => kv.Key.Parent)
                .OrderBy(Order)
                .ThenBy(p => p, StringComparer.Ordinal)
                .ToList();
            // 0号位 v2.28 §一（甲）：P5 台账启用「必要 Stage 无工序 ⇒ 前段产出 + 适用 LT」。
            //   缺真实 LT / WORK 证明不了时不产事件（该函数内部判定），不会伪造可消费时间。
            var childLpd = lpdIndex.TryGetValue(childKey, out var lpdHit) ? lpdHit : null;
            var childTasks = tasksBySource.TryGetValue(childKey, out var tasksHit)
                ? (IReadOnlyList<FinalTaskDraft>)tasksHit
                : Array.Empty<FinalTaskDraft>();
            var childLineage = childLpd?.DemandKey is string childDk
                               && lineageByDemandKey.TryGetValue(childDk, out var lineageHit)
                ? (IReadOnlyList<AllocationLineage>)lineageHit
                : Array.Empty<AllocationLineage>();
            var timeline = SharedSupplyLedger.BuildTimelineForDemandCore(
                request, childLpd, childTasks, childLineage, constraints);

            // ── 0号位 v2.22 §2.1：**逐父 + 逐来源余额**优先 ──
            //   原口径把「按业务顺序累加必要量」当作消费位置，等价于假定已提交量总是**连续前缀**。
            //   一旦释放形成来源空洞（A 让出 T1 的 40，B 仍占 T1 20 + T2 20），该假定会把 B 的两笔
            //   重排成「B 独占 T1 40」，把 A 的空洞填掉、把本可 T1 齐套的父件推到 T2 ——
            //   正是 0号位 明令不得再用「未扣的完整 timeline 推日期」的那类错。
            var bySourceStatus = TryComputeReadyTimesBySource(
                constraints, ledgerIndex, childKey, parents, timeline,
                out var bySourceReady, out var undecidableForChild, out var ledgerMismatchForChild,
                out var ambiguousPairsForChild, knownInsufficient, landedRequiredByEdge);

            // 账本错位独立计数（不论本 child 是否求成）—— 与「已知不足」「时间未知」分开。
            ledgerMismatchTotal += ledgerMismatchForChild;
            undecidableTotal += undecidableForChild;

            if (bySourceStatus == ReadySourceStatus.Ok)
            {
                foreach (var kv in bySourceReady) ready[kv.Key] = kv.Value;
                continue;
            }

            // ── 0号位 v2.29 §2.4（2026-12-09）：**错账不得 prefix、退 upEnd 或借空闲源** ──
            //   旧实现把「负账 / 超容量 / 来源消失 / 边歧义 / 无账」混成一个 false，一律退前缀 ——
            //   等于拿**错位的账**推出一个看似合法的日期（借别人的源）。
            //   现在只有「真实无账」（本子件没有任何已消费明细）才许可合法连续前缀；
            //   其余类别一律不给台账时点，保留既有 Task 事实，由硬门禁如实失败。
            if (bySourceStatus != ReadySourceStatus.NoLedger)
            {
                // 账口径不可证（错账 / 边身份未知 / 时间未知）⇒ 记入集合：
                //   调用方（如 P5 越序修复）不得再拿 childEnd+lag 兜底做移动。
                refusedChildren.Add(childKey);
                switch (bySourceStatus)
                {
                    case ReadySourceStatus.LedgerMismatch:
                        refusedLedgerMismatch++;
                        hardBlockedChildren.Add(childKey);
                        // 子件级账错：对该子件的所有真实父边都算受影响（错账不是某一条边能单独澄清的）。
                        foreach (var parentKey in parents)
                        {
                            hardBlockedPairs.Add((parentKey, childKey));
                        }
                        break;
                    case ReadySourceStatus.AmbiguousEdge:
                        refusedAmbiguousEdge++;
                        hardBlockedChildren.Add(childKey);
                        // 2026-12-12（0号位 v1.13 §1.4-⑤）：只拒**歧义的那几条边**，
                        //   同子件的合法父 B 不受牵连。
                        foreach (var pair in ambiguousPairsForChild)
                        {
                            hardBlockedPairs.Add(pair);
                        }
                        break;
                    case ReadySourceStatus.EmptyTimeline:
                        refusedEmptyTimeline++;
                        break;
                }
                continue;
            }

            decimal prefix = 0m;
            decimal cumulative = 0m;
            var index = 0;
            foreach (var parentKey in parents)
            {
                var pair = (Parent: parentKey, Child: childKey);
                if (constraints.CrossMaterialEdgeAmbiguous.Contains(pair)) break;
                if (!constraints.CrossMaterialEdges.TryGetValue(pair, out var edges) || edges.Count != 1) break;

                var edge = edges[0];
                if (edge.RequiredQty <= 0m) continue;   // 无数量约束 ⇒ 不产出台账结论（沿用既有时间口径）
                prefix += edge.RequiredQty;

                while (index < timeline.Count && cumulative < prefix)
                {
                    cumulative += timeline[index].Qty;
                    index++;
                }
                if (cumulative < prefix) break;

                ready[pair] = timeline[index - 1].At.AddMinutes((double)edge.LagMinutes);
            }
        }

        // 0号位 v2.23 §2.2：把两类缺口分开登记（只上报，不改判）。
        //   为什么只记一条：真实规模下可能是上万条边，逐条 TraceNote 会淹掉日志。
        if (reportSupplyGaps && (knownInsufficient.Count > 0 || undecidableTotal > 0 || ledgerMismatchTotal > 0
                                  || refusedLedgerMismatch > 0 || refusedAmbiguousEdge > 0 || refusedEmptyTimeline > 0))
        {
            var sample = knownInsufficient
                .Take(5)
                .Select(x => $"{x.Parent}→{x.Child} 必要{x.Required}/可用{x.Available}");
            constraints.TraceNotes.Add(new SolveTraceNote
            {
                Key = "*",
                ReasonCode = "K06_SHARED_SUPPLY_GAP_CLASSIFIED",
                Level = "Info",
                Message = $"共享供给台账：**已知不足 {knownInsufficient.Count} 条边**（有可入账供给事件但合计 < 必要量 ⇒ 应局部拒绝/计真实 U）、"
                          + $"**不可判 {undecidableTotal} 条边**（无任何可用供给事件 ⇒ 只能保守下界）"
                          + $"**；账本错位 {ledgerMismatchTotal} 条边**（来源失效/超容量/负账 ⇒ 不得据此算时点）"
                          + $"**；拒绝回退前缀：错账 {refusedLedgerMismatch} 个子件、边身份未知 {refusedAmbiguousEdge} 个、"
                          + $"时间未知 {refusedEmptyTimeline} 个**（均不注记时点，由硬门禁如实失败）"
                          + (knownInsufficient.Count > 0 ? "；例：" + string.Join("；", sample) : string.Empty)
            });
        }

        knownInsufficientOut = knownInsufficient;
        return ready;
    }

    /// <summary>
    /// **0号位 v2.24 §2.2 反例③（2026-12-08）：已知不足不得静默放行。**
    ///
    /// <para>问题：P5 对「已知不足」的边只是**不注记时点**，`CheckTaskDependencies` 随即退回
    /// `upEnd + lag` —— 那是个**更松**的下界：一条已被证明拿不到料的边，反而因为「算不出来」
    /// 而按上游完工放行。这与「不得简单退回 upEnd」直接冲突。</para>
    ///
    /// <para>判据：只有当这条边**真的被使用过**（任务依赖里存在 下游=父件、上游=子件 的配对）
    /// 才算违例；父件或子件根本没落定 ⇒ 该边未被执行，不构成违例。</para>
    /// </summary>
    /// <summary>
    /// **账口径不可证边的最终硬校验**（2026-12-12，0号位 v1.9 I-2）。
    ///
    /// <para>范围＝父件**已实际落 Task** 且 `CrossMaterialParentToChildren` 中真实存在该子件边；
    /// 不覆盖未排父件/独立边/时间未知（后者按既冻保守未证口径保留）。</para>
    /// <para>命中即硬失败：错账、非法来源、超容量、边身份冲突**不得**退 prefix/upEnd/借空闲源放行。</para>
    /// </summary>
    private static ValidationResult? CheckUnprovableLedgerEdges(
        IReadOnlySet<(string Parent, string Child)> refusedPairs,
        IReadOnlyList<FinalTaskDraft> tasks,
        ConstraintContext? constraints)
    {
        if (constraints is null || refusedPairs.Count == 0) return null;

        var landedParents = new HashSet<string>(
            tasks.Where(t => t is not null).Select(t => t.SourceDraftId), StringComparer.Ordinal);

        var hits = new List<string>();
        foreach (var (parentKey, childKey) in refusedPairs)
        {
            if (!landedParents.Contains(parentKey)) continue;
            if (!constraints.CrossMaterialParentToChildren.TryGetValue(parentKey, out var kids)) continue;
            if (!kids.Any(k => string.Equals(k, childKey, StringComparison.Ordinal))) continue;
            hits.Add($"{parentKey}->{childKey}");
        }

        if (hits.Count == 0) return null;

        return new ValidationResult
        {
            IsValid = false,
            ErrorMessage = "K06_SHARED_SUPPLY_LEDGER_UNPROVABLE: 共享供给账口径不可证（错账/边身份未知/超容量），"
                           + "不得按 upEnd/prefix 或空闲源放行；涉及边="
                           + string.Join(",", hits.OrderBy(h => h, StringComparer.Ordinal).Take(20))
        };
    }

    /// <summary>
    /// **撤销指定父件在四本共享供给账上的全部提交**（对称回滚）。
    ///
    /// <para>2026-12-16（0号位 补丁说明）：「若 P5 删改任务未同步相关四账，按现有 K06/I-2/I-3
    /// 完整事务与受影响闭包修复」。实证 check #5 剔除路径原先只删 Task/Share/Dependency，
    /// **四账仍记着已消费** ⇒ 后续需求按虚高已消费判可用量。本方法补齐该同步。</para>
    ///
    /// <para>对称性：以 `CommittedByParentSource` 的**逐父逐来源原值**为准，
    /// 从 `ConsumedBySource` / `ConsumedQty` 逐笔扣回，再删该父件的边账与逐父账；
    /// 扣到 0 即移除键（与既有写入侧「非正即删」口径一致）。**不动其它父件的份额。**</para>
    ///
    /// <para>⚠ 本方法只回滚账，不删 Task/Share/Dependency、不判业务合法性；
    /// 调用方须在同一事务边界内完成其余写集撤销与复核。</para>
    /// </summary>
    internal static bool RevokeSharedSupplyForParentsForTest(
        ConstraintContext constraints, IEnumerable<string> parentKeys)
        => RevokeSharedSupplyForParents(constraints, parentKeys);

    /// <summary>
    /// 测试钩子：单独驱动 PI 累计账的逐需求精确扣回（v1.9 §6.2 / H2）。
    /// </summary>
    internal static void RevokePiStageCommitForParentsForTest(
        InitialScheduleResult scheduleResult, ConstraintContext constraints,
        IEnumerable<string> parentKeys, IReadOnlyList<FinalTaskDraft> survivingTasks)
        => RevokePiStageCommitForParents(scheduleResult, constraints, parentKeys, survivingTasks);

    /// <summary>
    /// **PI 累计账的局部撤销**（2026-12-16，0号位 v1.9 §6.2 / H2「释放/重建 PiStageCommit」）。
    ///
    /// <para>【为什么不能按净量直接减】`PiStageCommitted` 的键是 `PI|物料|Stage`，
    /// **同一键上多个需求的登记被聚合**。撤一个需求时若按它的净量去减，会把同键其它需求的占用一并扣掉
    /// ⇒ 凭空放大可用量。故 P2 侧已补**逐需求归属明细**（`PiStageCommittedByDemand`），
    /// 本方法只扣该需求**自己那几笔**，与四本共享供给账的 `CommittedByParentSource` 同一思路。</para>
    ///
    /// <para>【部分剔除不扣】本账登记粒度 = **需求级批形成**，拆不到 Task。若该需求还有 Task 存活，
    /// 无法证明哪几笔属于被删的批 ⇒ **一笔不扣**（本账既定纪律：宁可多算占用，绝不放大可用量），
    /// 并留一条诊断说明，不静默。</para>
    ///
    /// <para>【无归属明细不猜】归属表**整体为空**而聚合账非空（历史快照 / 未带身份的登记）⇒
    /// 不扣、留痕。归属表非空但无该需求 ⇒ 该需求本就没有 PI 登记，属正常，不留痕。
    /// **不得**据此判整域失败 —— 本账当前只供诊断保全，不参与求解判定；
    /// 扣不精确是「账偏保守」，不是「结果不安全」。</para>
    ///
    /// <para>⚠ 只回滚账，不删 Task/Share/Dependency、不改任何业务判据与容差。</para>
    /// </summary>
    private static void RevokePiStageCommitForParents(
        InitialScheduleResult? scheduleResult,
        ConstraintContext constraints,
        IEnumerable<string> parentKeys,
        IReadOnlyList<FinalTaskDraft> survivingTasks)
    {
        if (scheduleResult is null) return;
        var byDemand = scheduleResult.PiStageCommittedByDemand;
        var aggregate = scheduleResult.PiStageCommitted;
        if (aggregate.Count == 0 && byDemand.Count == 0) return;

        var survivors = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in survivingTasks)
        {
            if (!string.IsNullOrEmpty(t.SourceDraftId)) survivors.Add(t.SourceDraftId);
        }

        var partialSkipped = 0;
        var unattributedSkipped = 0;
        foreach (var parent in parentKeys.Where(k => !string.IsNullOrEmpty(k))
                                         .Distinct(StringComparer.Ordinal).ToList())
        {
            if (survivors.Contains(parent)) { partialSkipped++; continue; }
            if (!byDemand.TryGetValue(parent, out var rows))
            {
                // 区分两种「查不到」：
                //   · 归属表**非空**却无该需求 ⇒ 该需求本就没有 PI 登记（绝大多数需求如此）＝正常，不留痕；
                //   · 归属表**整体为空**而聚合账非空 ⇒ 历史快照 / 未带身份的登记，才是真缺口，须留痕不静默。
                if (byDemand.Count == 0 && aggregate.Count > 0) unattributedSkipped++;
                continue;
            }

            foreach (var (pi, materialId, stage, qty) in rows)
            {
                if (qty <= 0m) continue;
                var aggKey = pi + "|" + materialId + "|" + stage;
                if (!aggregate.TryGetValue(aggKey, out var cur)) continue;
                var left = cur - qty;
                if (left > 0m) aggregate[aggKey] = left; else aggregate.Remove(aggKey);
            }

            byDemand.Remove(parent);
        }

        if (partialSkipped > 0 || unattributedSkipped > 0)
        {
            constraints.TraceNotes.Add(new SolveTraceNote
            {
                Key = "(k06-pi-revoke)",
                ReasonCode = "K06_PI_LEDGER_REVOKE_PARTIAL",
                Level = "Info",
                Message = $"PI 累计账局部撤销：部分剔除不扣 {partialSkipped} 个需求（登记粒度到批、拆不到 Task）、"
                          + $"无逐需求归属不扣 {unattributedSkipped} 个需求；两者均保留保守占用上界，不放大可用量。"
            });
        }
    }

    /// <summary>
    /// **0号位 r15099 裁决 v1.2 §2.3：扣回来源账前的安全预检（不许 Remove/clamp 吞错账）。**
    /// <para>聚合本次待撤父件对各 (子件,来源) 的扣减量，逐一证明：consumed 侧明细**真实存在**、
    /// 扣后**剩余非负**（各维对称）；子件级 consumedQty 同样存在且够扣。任一不满足 ⇒ 返回 false，
    /// 调用方**保持 FAILED**，不得像旧实现那样「缺键静默跳过 / left≤0 即 Remove」把错账吞掉。</para>
    /// <para>必须在删除 Task/份额**之前**调用（否则失败时状态已脏）；与 §2.4 暂存回滚同向。
    /// 对称账（Σcommitted=consumed）恒通过，既有合法撤销零回归。</para>
    /// </summary>
    private static bool CanSafelyRevokeSharedSupply(ConstraintContext constraints, IEnumerable<string> parentKeys)
    {
        var parents = parentKeys.Where(k => !string.IsNullOrEmpty(k))
                                .Distinct(StringComparer.Ordinal).ToList();

        // ── 0号位 f7bf0904 共同版收口函 §2.2：Edge↔ParentSource 对称预检 ＋ 负来源拒绝 ──────────
        //   旧实现只从已存在正 ParentSource 行算扣减 ⇒ Edge(P,C) 正量但 ParentSource 全缺行时两扣减字典空、
        //   直接 true，随后删 Edge 遗留 Consumed 账（不满足四账对称）；负 ParentSource 被 qty<=0 跳过非证合法。
        //   此处先证：① 受影响父件无负 ParentSource；② 每个正量 Edge(parent,child) 都有 ParentSource 明细
        //   且 Σ来源 == Edge（对称）。证不了 ⇒ false 一笔不动，调用方保持 FAILED。对称账恒通过 ⇒ 零回归。
        foreach (var parent in parents)
        {
            foreach (var k in constraints.SharedSupplyCommittedByParentSource.Keys
                         .Where(k => string.Equals(k.Parent, parent, StringComparison.Ordinal)))
            {
                if (constraints.SharedSupplyCommittedByParentSource[k] < 0m) return false; // 负来源 ⇒ 错账
            }

            foreach (var ek in constraints.SharedSupplyCommittedByEdge.Keys
                         .Where(k => string.Equals(k.Parent, parent, StringComparison.Ordinal)).ToList())
            {
                var edgeQty = constraints.SharedSupplyCommittedByEdge[ek];
                if (edgeQty <= 0m) continue;
                var sourceSum = constraints.SharedSupplyCommittedByParentSource
                    .Where(kv => string.Equals(kv.Key.Parent, parent, StringComparison.Ordinal)
                              && string.Equals(kv.Key.Child, ek.Child, StringComparison.Ordinal))
                    .Sum(kv => kv.Value);
                if (sourceSum != edgeQty) return false; // 缺明细/不对称 ⇒ 不得借 Remove 吞账
            }
        }

        var deductBySource = new Dictionary<(string Child, string Source), decimal>();
        var deductByChild = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var parent in parents)
        {
            foreach (var k in constraints.SharedSupplyCommittedByParentSource.Keys
                         .Where(k => string.Equals(k.Parent, parent, StringComparison.Ordinal)).ToList())
            {
                var qty = constraints.SharedSupplyCommittedByParentSource[k];
                if (qty <= 0m) continue;
                var csKey = (k.Child, k.SourceId);
                deductBySource[csKey] = deductBySource.GetValueOrDefault(csKey) + qty;
                deductByChild[k.Child] = deductByChild.GetValueOrDefault(k.Child) + qty;
            }
        }

        foreach (var kv in deductBySource)
        {
            if (!constraints.SharedSupplyConsumedBySource.TryGetValue(kv.Key, out var cs)) return false; // 缺键
            if (cs < kv.Value) return false;   // 扣后剩余为负 ⇒ 错账，不得吞
        }
        foreach (var kv in deductByChild)
        {
            if (!constraints.SharedSupplyConsumedQty.TryGetValue(kv.Key, out var cq)) return false;
            if (cq < kv.Value) return false;
        }
        return true;
    }

    private static bool RevokeSharedSupplyForParents(ConstraintContext constraints, IEnumerable<string> parentKeys)
    {
        // 0号位 r15099 裁决 v1.2 §2.3：扣回来源账先证「待撤来源明细真实存在、各维对称、剩余非负、容量不超」；
        //   证不了 ⇒ 返回 false 且**一笔不动**（原子），由调用方保持 FAILED。
        //   不得借下方 left≤0 即 Remove / 缺键静默跳过吞掉错账。check#5 / K06 / DEPORD 三路径共用本安全原则。
        //   对称账（Σcommitted == consumed）恒通过 ⇒ 既有合法撤销零回归。
        if (!CanSafelyRevokeSharedSupply(constraints, parentKeys)) return false;

        foreach (var parent in parentKeys.Where(k => !string.IsNullOrEmpty(k))
                                         .Distinct(StringComparer.Ordinal).ToList())
        {
            var psKeys = constraints.SharedSupplyCommittedByParentSource.Keys
                .Where(k => string.Equals(k.Parent, parent, StringComparison.Ordinal)).ToList();

            foreach (var k in psKeys)
            {
                var qty = constraints.SharedSupplyCommittedByParentSource[k];
                constraints.SharedSupplyCommittedByParentSource.Remove(k);
                if (qty <= 0m) continue;

                var csKey = (ChildKey: k.Child, SourceId: k.SourceId);
                if (constraints.SharedSupplyConsumedBySource.TryGetValue(csKey, out var cs))
                {
                    var left = cs - qty;
                    if (left > 0m) constraints.SharedSupplyConsumedBySource[csKey] = left;
                    else constraints.SharedSupplyConsumedBySource.Remove(csKey);
                }

                if (constraints.SharedSupplyConsumedQty.TryGetValue(k.Child, out var cq))
                {
                    var left = cq - qty;
                    if (left > 0m) constraints.SharedSupplyConsumedQty[k.Child] = left;
                    else constraints.SharedSupplyConsumedQty.Remove(k.Child);
                }
            }

            var edgeKeys = constraints.SharedSupplyCommittedByEdge.Keys
                .Where(k => string.Equals(k.Parent, parent, StringComparison.Ordinal)).ToList();
            foreach (var k in edgeKeys) constraints.SharedSupplyCommittedByEdge.Remove(k);
        }

        return true;
    }

    /// <summary>
    /// §2.3 共享合批减量：FinalTaskDraft 为 init-only，重建实例（镜像 WithCriticalPath 全字段，漏拷=身份/批键丢失）。
    /// 按 newQty/oldQty 同比缩 Quantity / PlannedProcessQty / EffectiveProcessMinutes / Duration 的**加工分量**，
    /// Setup 与 PlannedStart/End 占用窗原样保留（减量后占用窗不小于实际所需，方向保守、不凭空造重叠；
    /// Timing 按真实份额精缩属 §2.4 全量重验后续）。
    /// </summary>
    private static FinalTaskDraft WithReducedQuantity(FinalTaskDraft task, decimal newQty, decimal ratio, string? newSourceDraftId = null)
        => new FinalTaskDraft
        {
            FinalDraftId = task.FinalDraftId,
            // §2.3 Case A：锚点被撤、合法成员存活时把锚点重指派到存活成员（null ⇒ 原锚点不变，Case B 零回归）。
            SourceDraftId = newSourceDraftId ?? task.SourceDraftId,
            MaterialId = task.MaterialId,
            FactoryId = task.FactoryId,
            StageCode = task.StageCode,
            OperationCode = task.OperationCode,
            OperationSeq = task.OperationSeq,
            TaskType = task.TaskType,
            IsCriticalPath = task.IsCriticalPath,
            ResourceId = task.ResourceId,
            ResourceCode = task.ResourceCode,
            RouteCode = task.RouteCode,
            PathId = task.PathId,
            Quantity = newQty,
            PlannedProcessQty = task.PlannedProcessQty * ratio,
            UOM = task.UOM,
            PlannedStartTime = task.PlannedStartTime,
            PlannedEndTime = task.PlannedEndTime,
            SetupTime = task.SetupTime,
            EffectiveProcessMinutes = task.EffectiveProcessMinutes * ratio,
            Duration = task.Duration.HasValue ? (task.Duration.Value - task.SetupTime) * ratio + task.SetupTime : null,
            SetupSource = task.SetupSource,
            Priority = task.Priority,
            IsVirtual = task.IsVirtual,
            ExecutionBatchDraftKey = task.ExecutionBatchDraftKey,
            ContinuationKey = task.ContinuationKey,
            StageExecutionBatchDraftKey = task.StageExecutionBatchDraftKey,
            StageExecutionBatchQty = task.StageExecutionBatchQty,
            ExistingMESPlanReleaseId = task.ExistingMESPlanReleaseId,
            ExecutionLockId = task.ExecutionLockId
        };

    /// <summary>
    /// **0号位 r15099 裁决 v1.2 §2.3：共享合批撤销成员须同步减存活 Task 的物理加工量与 ATS，不只清血缘。**
    /// <para>旧实现仅清 <c>mergeLineage</c> 贡献，存活合批 Task 的 <c>Quantity</c>/<c>PlannedProcessQty</c>
    /// 与其 <c>allocationShares</c> 仍含被撤成员份额 ⇒ 凭空多产、ATS 虚高、被撤成员因份额仍在而漏计 U。</para>
    /// <para>现口径：对每个存活合批 Task，按被撤成员**真实血缘份额**合计 removedShare，
    /// <c>Quantity -= removedShare</c>、<c>PlannedProcessQty</c> 按 newQty/oldQty 同比缩（保持投入/产出比），
    /// 并移除该 Task 上属于被撤成员 AllocationSequence 的份额；血缘同步剔除被撤贡献（空则删键）。
    /// 锚点自身份额不动 ⇒ 合法成员保留（「能安全拆分时保留合法成员」）。</para>
    /// <para>占用窗由 Task 派生：减量后保留原 Start/End/Setup 只让占用窗不小于实际所需，方向保守、不凭空造重叠
    /// （与既有「撤销后存活 Task 占用窗不被改动」反例同口径）。Timing 按真实份额精缩属 §2.4 全量重验后续。</para>
    /// <para>K06 已知不足与 DEPORD 两条局部撤销路径**共用本函数**（裁决 §2.3 一致安全原则、优先复用）。</para>
    /// </summary>
    private static void ReduceSharedTaskForRevokedMembers(
        List<FinalTaskDraft> tasks,
        List<AllocationTaskShare> allocationShares,
        Dictionary<string, List<(string DemandKey, decimal ShareQty)>> mergeLineage,
        HashSet<string> revokedKeys,
        DomainSolveRequest request)
    {
        if (mergeLineage.Count == 0 || revokedKeys.Count == 0) return;

        var taskById = new Dictionary<string, FinalTaskDraft>(StringComparer.Ordinal);
        foreach (var t in tasks)
        {
            if (!string.IsNullOrEmpty(t.FinalDraftId)) taskById[t.FinalDraftId] = t;
        }
        // 被撤成员需求 → 其 AllocationSequence（份额按 seq 归属）。
        var revokedSeqs = new HashSet<long>();
        foreach (var d in request.LogicalProductionDemands)
        {
            if (d?.LogicalDemandKey is string lk && revokedKeys.Contains(lk))
                revokedSeqs.Add(d.AllocationSequence);
        }

        foreach (var key in mergeLineage.Keys.ToList())
        {
            var contributions = mergeLineage[key];
            var removedShare = contributions.Where(c => revokedKeys.Contains(c.DemandKey)).Sum(c => c.ShareQty);
            var kept = contributions.Where(c => !revokedKeys.Contains(c.DemandKey)).ToList();

            if (removedShare > 0m && taskById.TryGetValue(key, out var task))
            {
                var oldQty = task.Quantity;
                var newQty = oldQty - removedShare;
                if (newQty >= 0m && oldQty > 0m)
                {
                    // init-only ⇒ 重建实例并替换列表元素（FinalDraftId 唯一）。
                    var rebuilt = WithReducedQuantity(task, newQty, newQty / oldQty);
                    var idx = tasks.FindIndex(t => string.Equals(t.FinalDraftId, key, StringComparison.Ordinal));
                    if (idx >= 0) tasks[idx] = rebuilt;
                    // 移除该 Task 上被撤成员 seq 的份额（ATS 同步）；锚点/合法成员份额不动。
                    allocationShares.RemoveAll(s =>
                        string.Equals(s.FinalDraftId, key, StringComparison.Ordinal)
                        && revokedSeqs.Contains(s.AllocationSequence));
                }
            }

            if (kept.Count == 0) mergeLineage.Remove(key);
            else if (kept.Count != contributions.Count) mergeLineage[key] = kept;
        }
    }

    /// <summary>
    /// **0号位 r15099 裁决 v1.2 §2.3 Case A：合批锚点被撤、合法成员存活 ⇒ 拆分保留合法成员，不整 Task 连坐。**
    /// <para>旧实现按 <c>SourceDraftId ∈ revokedKeys</c> 命中合批 Task 后整条 <c>RemoveAll</c> ⇒
    /// 并入该 Task 的**合法成员**份额一并被删、产出被连坐撤销（成员本不违例）。
    /// 裁决「能安全拆分时保留合法成员，不能安全拆分时撤销确受影响的合法批闭包并记录各成员真实 U」。</para>
    /// <para>现口径：对每个「锚点被撤且有合法存活成员」的合批 Task——
    /// 锚点份额＝<c>Quantity − Σ合批成员份额</c>（锚点是隐式残差）；把 <c>Quantity</c> 减到**仅存活成员份额之和**、
    /// <c>SourceDraftId</c> 重指派到首个存活成员（其份额转为新的隐式残差锚点）、加工分量按 newQty/oldQty 同比缩；
    /// 只移除被撤需求（锚点＋被撤成员）AllocationSequence 的份额，存活成员份额不动；
    /// 血缘剔除新锚点与被撤成员、保留其它存活成员（空则删键）。</para>
    /// <para>返回**已拆分保留**的 Task FinalDraftId 集合，调用方据此把它们从整撤集合排除。
    /// 无合法存活成员（survivors 空）或减量后非正 ⇒ 不拆，交回原整撤路径（保守）。
    /// 拆分后状态仍须过复核（CheckKnownInsufficientEdges/CheckTaskDependencies/数量闭合）；
    /// 不能安全拆分时复核失败 ⇒ 保持 FAILED（与既有「复核不过保持 FAILED」同口径）。
    /// 占用窗保留原 Start/End/Setup（conservative，不造重叠）；Timing 精缩属 §2.4 后续。
    /// K06 已知不足与 DEPORD 两条局部撤销路径**共用本函数**（§2.3 一致安全原则）。</para>
    /// </summary>
    private static HashSet<string> SplitMergedTasksForRevokedAnchors(
        List<FinalTaskDraft> tasks,
        List<AllocationTaskShare> allocationShares,
        Dictionary<string, List<(string DemandKey, decimal ShareQty)>> mergeLineage,
        HashSet<string> revokedKeys,
        DomainSolveRequest request)
    {
        var splitIds = new HashSet<string>(StringComparer.Ordinal);
        if (mergeLineage.Count == 0 || revokedKeys.Count == 0) return splitIds;

        // 被撤需求 → AllocationSequence（份额按 seq 归属）。
        var revokedSeqs = new HashSet<long>();
        foreach (var d in request.LogicalProductionDemands)
        {
            if (d?.LogicalDemandKey is string lk && revokedKeys.Contains(lk))
                revokedSeqs.Add(d.AllocationSequence);
        }

        foreach (var task in tasks.ToList())
        {
            // 只处理「锚点被撤」的合批 Task（SourceDraftId 命中且有合批血缘）。
            if (string.IsNullOrEmpty(task.SourceDraftId) || !revokedKeys.Contains(task.SourceDraftId)) continue;
            if (!mergeLineage.TryGetValue(task.FinalDraftId, out var contributions)) continue;

            var survivors = contributions.Where(c => !revokedKeys.Contains(c.DemandKey)).ToList();
            if (survivors.Count == 0) continue;   // 无合法存活成员 ⇒ 原整撤路径。

            var oldQty = task.Quantity;
            var newQty = survivors.Sum(c => c.ShareQty);   // 仅保留合法成员份额（锚点＋被撤成员份额一并减）。
            if (newQty <= 0m || oldQty <= 0m) continue;     // 无法安全拆分 ⇒ 原整撤路径。

            var newAnchor = survivors[0].DemandKey;
            var rebuilt = WithReducedQuantity(task, newQty, newQty / oldQty, newAnchor);
            var idx = tasks.FindIndex(t => string.Equals(t.FinalDraftId, task.FinalDraftId, StringComparison.Ordinal));
            if (idx < 0) continue;
            tasks[idx] = rebuilt;
            splitIds.Add(task.FinalDraftId);

            // 只移被撤需求（锚点＋被撤成员）seq 的份额；存活成员份额不动。
            allocationShares.RemoveAll(s =>
                string.Equals(s.FinalDraftId, task.FinalDraftId, StringComparison.Ordinal)
                && revokedSeqs.Contains(s.AllocationSequence));

            // 新锚点转为隐式残差 ⇒ 从成员列表剔除；保留其它存活成员（空则删键）。
            var kept = survivors.Where(c => !string.Equals(c.DemandKey, newAnchor, StringComparison.Ordinal)).ToList();
            if (kept.Count == 0) mergeLineage.Remove(task.FinalDraftId);
            else mergeLineage[task.FinalDraftId] = kept;
        }
        return splitIds;
    }

    /// <summary>
    /// **0号位 r15099 裁决 v1.2 §2.2：已有 U 记录时仍须补本次撤销量（增量不丢不重）。**
    /// <para>旧实现：只要 <paramref name="unscheduledTasks"/> 或 <paramref name="materialInsufficientUnscheduled"/>
    /// 已有该需求记录就 `continue` ⇒ 本次撤销新增的未排量被吞（Q100/S60/U40 撤 S60 后仍 U40，应 U100）。</para>
    /// <para>现口径（裁决逐字）：「按真实 LogicalDemandKey、互斥合法终态份额及真实剩余净量计算最终缺口，
    /// **扣已报 U，仅追加差额**」。最终缺口 = 净量 − 撤销后存活份额；已报 U = 预存 + 本次已登记；
    /// 仅当差额 &gt; 0 才追加，故不丢（补差额）不重（差额为 0 不再加）。
    /// 同 AllocationSequence 多需求归属沿用既有按 seq 归集口径，不跨 Stage/OP 重复计量。</para>
    /// <para>K06 已知不足与 DEPORD 两条局部撤销路径**共用本函数**（裁决 §2.3「一致安全原则、优先复用」）。</para>
    /// </summary>
    private static void AppendRevokeUnscheduledIncrement(
        string parentKey,
        string reason,
        DomainSolveRequest request,
        List<AllocationTaskShare> allocationShares,
        IReadOnlyList<UnscheduledTaskResult> unscheduledTasks,
        List<UnscheduledTaskResult> materialInsufficientUnscheduled)
    {
        var demands = request.LogicalProductionDemands
            .Where(d => string.Equals(d.LogicalDemandKey, parentKey, StringComparison.Ordinal))
            .ToList();
        var net = demands.Sum(d => d.NetOutputQty);
        var seqs = demands.Select(d => d.AllocationSequence).ToHashSet();
        var survived = allocationShares.Where(s => seqs.Contains(s.AllocationSequence))
                                       .Sum(s => s.ComponentQty);
        var finalGap = net - survived;
        if (finalGap <= 0m) return;

        var alreadyReported =
            unscheduledTasks.Where(u => string.Equals(u.DraftId, parentKey, StringComparison.Ordinal))
                            .Sum(u => u.UnscheduledQty)
            + materialInsufficientUnscheduled.Where(u => string.Equals(u.DraftId, parentKey, StringComparison.Ordinal))
                                             .Sum(u => u.UnscheduledQty);
        var increment = finalGap - alreadyReported;
        if (increment <= 0m) return;

        materialInsufficientUnscheduled.Add(new UnscheduledTaskResult
        {
            DraftId = parentKey,
            Reason = reason,
            UnscheduledQty = increment
        });
    }

    private static ValidationResult? CheckKnownInsufficientEdges(
        IReadOnlyList<(string Parent, string Child, decimal Required, decimal Available)> knownInsufficient,
        List<FinalTaskDraft> tasks,
        List<FinalTaskPeggingDraft> taskDependencies,
        // 0号位 v2.29 §2.4：「已知不足仅以已存在 TaskDependency 配对触发拒绝（**未生成边不能等同未消费**）。
        //   必要边已实际消费但缺 TaskDependency 也必须核」⇒ 传四账，用「已实际消费」补第二条判据。
        ConstraintContext? constraints = null)
    {
        if (knownInsufficient.Count == 0) return null;

        var taskById = new Dictionary<string, FinalTaskDraft>(StringComparer.Ordinal);
        foreach (var t in tasks) taskById[t.FinalDraftId] = t;

        foreach (var (parentKey, childKey, required, available) in knownInsufficient)
        {
            foreach (var dep in taskDependencies)
            {
                if (!taskById.TryGetValue(dep.DownstreamFinalDraftId, out var downstream)) continue;
                if (!taskById.TryGetValue(dep.UpstreamFinalDraftId, out var upstream)) continue;
                if (!string.Equals(downstream.SourceDraftId, parentKey, StringComparison.Ordinal)) continue;
                if (!string.Equals(upstream.SourceDraftId, childKey, StringComparison.Ordinal)) continue;

                return new ValidationResult
                {
                    IsValid = false,
                    ErrorMessage =
                        $"K06_SHARED_SUPPLY_UNREACHED|parent={parentKey}|child={childKey}"
                        + $"|required={required.ToString("G29", CultureInfo.InvariantCulture)}"
                        + $"|available={available.ToString("G29", CultureInfo.InvariantCulture)}"
                        + $"|shortfall={(required - available).ToString("G29", CultureInfo.InvariantCulture)}"
                        + $"|down={downstream.FinalDraftId}|up={upstream.FinalDraftId}"
                        + $" 共享供给按真实足迹判定为**已知不足**（必要 {required:0.####} / 可得 {available:0.####}），"
                        + "该边却已产生任务 ⇒ 不得按 upEnd 静默放行；应按局部未闭合处理（真实 U），不得倒推为已满足。"
                };
            }

            // ── 0号位 v2.29 §2.4：「未生成边不能等同未消费」──
            //   该边在四账里**已实际消费**（父件确实拿了子件的供给），只是没生成 TaskDependency 配对；
            //   缺依赖行不是「没用过」⇒ 同样必须判违例，不得因此放行。
            if (constraints is not null)
            {
                var consumed = constraints.SharedSupplyCommittedByEdge.GetValueOrDefault((parentKey, childKey));
                if (consumed > 0m)
                {
                    return new ValidationResult
                    {
                        IsValid = false,
                        ErrorMessage =
                            $"K06_SHARED_SUPPLY_UNREACHED|parent={parentKey}|child={childKey}"
                            + $"|required={required.ToString("G29", CultureInfo.InvariantCulture)}"
                            + $"|available={available.ToString("G29", CultureInfo.InvariantCulture)}"
                            + $"|shortfall={(required - available).ToString("G29", CultureInfo.InvariantCulture)}"
                            + $"|consumed={consumed.ToString("G29", CultureInfo.InvariantCulture)}"
                            + " 共享供给按真实足迹判定为**已知不足**，且该边**已实际消费**"
                            + "（四账有记账，但缺 TaskDependency 配对）：缺依赖行不能等同未消费，"
                            + "应按局部未闭合处理（真实 U），不得倒推为已满足。"
                    };
                }
            }
        }

        return null;
    }

    /// <summary>测试钩子：与生产**同一份实现**（不另写公式）。返回 null = 不构成违例。</summary>
    internal static string? CheckKnownInsufficientEdgesForTest(
        IReadOnlyList<(string Parent, string Child, decimal Required, decimal Available)> knownInsufficient,
        List<FinalTaskDraft> tasks,
        List<FinalTaskPeggingDraft> taskDependencies,
        ConstraintContext? constraints = null)
        => CheckKnownInsufficientEdges(knownInsufficient, tasks, taskDependencies, constraints)?.ErrorMessage;

    /// <summary>
    /// 测试钩子：直接跑 <see cref="ComputeLedgerReadyTimes"/>（**逐字同一份实现**），
    /// 供 P5 台账口径的单测使用 —— 与 <see cref="CheckTaskDependenciesForTest"/> 同一纪律：
    /// 判据只有一份，测试不得另抄一份公式自证。
    /// </summary>
    internal static Dictionary<(string Parent, string Child), DateTime> ComputeLedgerReadyTimesForTest(
        DomainSolveRequest request,
        List<FinalTaskDraft> tasks,
        ConstraintContext constraints,
        bool reportSupplyGaps = false,
        IReadOnlyDictionary<string, decimal>? landedOriginalShareByDemand = null)
        => ComputeLedgerReadyTimes(request, tasks, constraints, reportSupplyGaps, landedOriginalShareByDemand);

    /// <summary>
    /// 由「合法已落批的原始需求份额」推导每条边的**实际必要量**（0号位 v2.24 §2.2）。
    ///
    /// <para>分母取父件净产出（线性 BOM 下 边单耗 = `RequiredQty / 父净量`），
    /// 父件落了 20/50 ⇒ 该边只需 20/50 的量。**判定与失败报文共用本方法**，
    /// 不得各写一份公式（否则「报文里的 required」与「实际比的门槛」分叉）。</para>
    ///
    /// <para>只在 `landed > 0` 时入表；未入表的边由调用方回退台账口径。</para>
    /// </summary>
    /// <summary>
    /// 测试钩子：与生产**同一份实现**（不另写折算公式）。
    /// 用于钉住「线性折算 / 多批汇总 / 多边回退 / 超额封顶 / 小数折算」这四处（0号位 v2.29 §2.4）。
    /// </summary>
    internal static Dictionary<(string Parent, string Child), decimal> BuildLandedRequiredByEdgeForTest(
        DomainSolveRequest request,
        ConstraintContext constraints,
        IReadOnlyDictionary<string, decimal>? landedOriginalShareByDemand)
        => BuildLandedRequiredByEdge(request, constraints, landedOriginalShareByDemand);

    private static Dictionary<(string Parent, string Child), decimal> BuildLandedRequiredByEdge(
        DomainSolveRequest request,
        ConstraintContext constraints,
        IReadOnlyDictionary<string, decimal>? landedOriginalShareByDemand)
    {
        var result = new Dictionary<(string Parent, string Child), decimal>();
        if (landedOriginalShareByDemand is not { Count: > 0 }) return result;

        var netOutputByDemand = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var d in request.LogicalProductionDemands)
        {
            if (d?.LogicalDemandKey is string demandKey) netOutputByDemand[demandKey] = d.NetOutputQty;
        }

        foreach (var kv in constraints.CrossMaterialEdges)
        {
            if (kv.Value.Count != 1) continue;
            var edge = kv.Value[0];
            if (edge.RequiredQty <= 0m) continue;
            if (!landedOriginalShareByDemand.TryGetValue(kv.Key.Parent, out var landed) || landed <= 0m) continue;
            if (!netOutputByDemand.TryGetValue(kv.Key.Parent, out var parentQty) || parentQty <= 0m) continue;

            var fraction = landed >= parentQty ? 1m : landed / parentQty;
            result[kv.Key] = edge.RequiredQty * fraction;
        }

        return result;
    }

    /// <summary>
    /// **逐父 + 逐来源余额**求「本父必要量最早达成时点」（0号位 v2.22 §2.1）。
    ///
    /// <para>口径：对每个父件，先扣掉**其它父件**在该子件各来源上的真实已提交量（自己的承接不扣，
    /// 否则自己的份额会被当成已被别人吃掉），再按供给时点求累计首次 ≥ 本边必要量的时点，加适用 LT。</para>
    ///
    /// <para>启用条件（任一不满足即返回 <c>false</c>，由调用方退回原「业务顺序前缀」口径）：
    /// ① 该子件逐父来源账非空，且与 `SharedSupplyConsumedBySource`、`SharedSupplyConsumedQty` 两个总量
    /// 账在容差内对得上 —— 对不上说明写入点有遗漏，用它反而会算早；
    /// ② 该子件的每条参与边都必须是唯一、非歧义边。</para>
    /// </summary>
    /// <summary>
    /// 按**本父件在该子件各来源上的已提交份额**求齐套时点。
    ///
    /// <para>判定路径（<see cref="TryComputeReadyTimesBySource"/>）与失败报文
    /// （<see cref="DescribeLedgerEdge"/>）必须用**同一份**判据 —— 否则会出现
    /// 「报文说池子够、判定说本父没份」的误导（审查 2026-12-09 LOW）。</para>
    ///
    /// <para>返回 <c>false</c> ＝ 足迹引用的来源已不在时间线上、或超该事件真实容量
    /// （账本错位）⇒ 不得据此算时点。</para>
    /// </summary>
    private static bool TryComputeParentOwnReach(
        IReadOnlyList<SupplyEvent> timeline,
        IReadOnlyDictionary<(string Parent, string Source), decimal> byParentSource,
        string parentKey,
        decimal required,
        decimal tolerance,
        out DateTime? reached,
        out decimal ownTotal,
        out string failReason)
    {
        reached = null;
        ownTotal = 0m;
        failReason = string.Empty;

        var eventAtBySource = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        var eventQtyBySource = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var ev in timeline)
        {
            eventAtBySource[ev.SourceId] = ev.At;
            eventQtyBySource[ev.SourceId] = eventQtyBySource.GetValueOrDefault(ev.SourceId) + ev.Qty;
        }

        var ownSlices = new List<SupplyEvent>();
        foreach (var kv in byParentSource)
        {
            if (!string.Equals(kv.Key.Parent, parentKey, StringComparison.Ordinal)) continue;
            if (kv.Value <= 0m) continue;
            // 来源必须仍在当前时间线上，且不得超该事件真实容量（否则是**账本错位**，不得据此算时点）。
            if (!eventAtBySource.TryGetValue(kv.Key.Source, out var ownAt))
            {
                failReason = "SOURCE_NOT_LIVE";
                return false;
            }
            if (kv.Value > eventQtyBySource[kv.Key.Source] + tolerance)
            {
                failReason = "CAPACITY_EXCEEDED";
                return false;
            }
            ownSlices.Add(new SupplyEvent(ownAt, kv.Value, kv.Key.Source));
            ownTotal += kv.Value;
        }

        ownSlices.Sort((a, b) => a.At != b.At
            ? a.At.CompareTo(b.At)
            : string.CompareOrdinal(a.SourceId, b.SourceId));

        reached = SharedSupplyLedger.EarliestReach(ownSlices, required);
        return true;
    }

    /// <summary>
    /// P5 逐来源口径的**结果分类**（0号位 v2.29 §2.4）。
    ///
    /// <para>原文：「必须区分真实无账且可证明合法连续前缀、已知不足、身份/时间未知、错账；
    /// **错账不得 prefix、退 upEnd 或借空闲源**」。</para>
    /// <para>⇒ 只有 <see cref="NoLedger"/>（本子件确实没有任何已消费明细）才允许退回
    /// 「业务顺序连续前缀」；其余失败类别一律**不给时点**，由硬门禁如实失败，
    /// 不再拿错位的账、歧义的边或空时间线推出一个看似合法的日期。</para>
    /// </summary>
    internal enum ReadySourceStatus
    {
        /// <summary>逐来源口径成立。</summary>
        Ok,

        /// <summary>真实无账：本子件没有任何已消费明细 —— 合法连续前缀回退的**唯一**许可。</summary>
        NoLedger,

        /// <summary>
        /// **错账**：负账 / 来源总账与逐父明细不符 / 来源已不在当前时间线 / 超出事件容量 /
        /// 本父足迹不合法。不得 prefix（否则等于借别人的源、或替错账圆场）。
        /// </summary>
        LedgerMismatch,

        /// <summary>**身份未知**：同父同子多边 / 已登记歧义 —— 无法证明哪条边消费了哪些来源。</summary>
        AmbiguousEdge,

        /// <summary>**时间未知**：时间线上没有任何可用供给事件（含被剔除的自身生产占位）。</summary>
        EmptyTimeline
    }

    private static ReadySourceStatus TryComputeReadyTimesBySource(
        ConstraintContext constraints,
        SharedSupplyLedger.SupplyLedgerIndex ledgerIndex,
        string childKey,
        IReadOnlyList<string> parents,
        IReadOnlyList<SupplyEvent> timeline,
        out Dictionary<(string Parent, string Child), DateTime> ready,
        out int undecidableEdges,
        // 0号位 v1.47 §2.2 鉴别反例③：**账本错位**（来源失效/超容量）独立计数，
        //   与「已知不足」「时间未知」分开 —— 三类必须走不同出口。
        out int ledgerMismatchEdges,
        // 2026-12-12（0号位 v1.13 §1.4）：歧义**按 (Parent,Child) 边**返回，供最终硬闸只拒受影响边。
        out IReadOnlyList<(string Parent, string Child)> ambiguousPairs,
        // 0号位 v2.23 §2.2：必须区分「已知不足」与「不可判」——
        //   已知不足 = 有可入账供给事件、但合计 < 本边必要量 ⇒ 应局部拒绝 / 真实 U；
        //   不可判   = 台账里没有任何可用供给事件（LT-only / 时间未知）⇒ 只能保守下界。
        List<(string Parent, string Child, decimal Required, decimal Available)>? knownInsufficient = null,
        // 0号位 v2.24 §2.2：由**合法已落原始份额**推导的实际必要量（父件实际落了 50，就应按 50 判）。
        IReadOnlyDictionary<(string Parent, string Child), decimal>? landedRequiredByEdge = null)
    {
        const decimal Tolerance = 0.0001m;

        ready = new Dictionary<(string, string), DateTime>();
        undecidableEdges = 0;
        ledgerMismatchEdges = 0;
        ambiguousPairs = Array.Empty<(string, string)>();
        var committedTotal = constraints.SharedSupplyConsumedQty.TryGetValue(childKey, out var ct) ? ct : 0m;
        if (committedTotal < -Tolerance) return ReadySourceStatus.LedgerMismatch;   // 负账 = 错账

        // 2026-12-12（0号位 v1.13 §1.4）：**边身份唯一性必须先判**，不能等消费账检查之后——
        //   否则「有事件、但四账空」会先返回 NoLedger，歧义边永远进不了 hardBlockedChildren，
        //   最终硬闸漏检、可能按 upEnd/prefix 放行。
        //   也不得让空时间线掩盖已确定的身份歧义（先歧义、后 EmptyTimeline）。
        var ambiguousFound = new List<(string Parent, string Child)>();
        foreach (var parentKey in parents)
        {
            var pair = (Parent: parentKey, Child: childKey);
            if (constraints.CrossMaterialEdgeAmbiguous.Contains(pair)
                || !constraints.CrossMaterialEdges.TryGetValue(pair, out var edges)
                || edges.Count != 1)
            {
                ambiguousFound.Add(pair);
            }
        }
        if (ambiguousFound.Count > 0)
        {
            ambiguousPairs = ambiguousFound;
            return ReadySourceStatus.AmbiguousEdge;
        }

        // 时间线为空 ⇒ **时间未知**（无任何可用供给事件，含被剔除的自身生产占位）。
        if (timeline.Count == 0) return ReadySourceStatus.EmptyTimeline;

        // ── 0号位 v2.23 §2.2：不能只核三个**子件级总数**，必须逐键核 ──
        //   ① 每 (child, source)：总账 = 逐父明细合计，且不超该来源的真实事件容量、来源仍在 timeline；
        //   ② 每 (parent, child)：逐父边提交量 = 该父的来源明细合计；
        //   ③ 合计 = 子件总消费。任一不满足 ⇒ 整段退回前缀口径（不拿错位的账算早）。
        //
        //   v2.23 §2.3：逐父明细改读**索引**（按期建一次），不再每个 child 扫全字典。
        var byParentSource = ledgerIndex.ForChild(childKey);

        var bySource = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var detailBySource = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var kv in byParentSource)
        {
            if (kv.Value < -Tolerance) return ReadySourceStatus.LedgerMismatch;   // 负份额 = 错账
            detailBySource[kv.Key.Source] = detailBySource.GetValueOrDefault(kv.Key.Source) + kv.Value;
        }

        var detailTotal = 0m;
        foreach (var v in detailBySource.Values) detailTotal += v;

        // 「来源总账」仍要读一次（它不在索引里：它是写入点的原子账，不是逐父派生）。
        var hasSourceLedger = false;
        foreach (var kv in constraints.SharedSupplyConsumedBySource)
        {
            if (!string.Equals(kv.Key.ChildKey, childKey, StringComparison.Ordinal)) continue;
            if (kv.Value < -Tolerance) return ReadySourceStatus.LedgerMismatch;   // 负账 = 错账
            bySource[kv.Key.SourceId] = bySource.GetValueOrDefault(kv.Key.SourceId) + kv.Value;
            hasSourceLedger = true;
        }

        // ── 0号位 v2.29 §2.4「四账集合对称」：**真实无账 = 三本账都为空** ──
        //   旧实现只看「逐父明细为空」就判 NoLedger（可退前缀）——
        //   若子件总消费或来源账有量、只是缺逐父明细，那是**缺一本账**（错账），
        //   退前缀会拿残缺的账推出一个合法日期。⇒ 有任一量在，就必须判错账。
        // 2026-12-12（0号位 v1.13 §1.4-②）：`NoLedger` 只在「边身份已证 + 四账确无消费」时成立。
        //   第四本 `SharedSupplyCommittedByEdge` 也要核：提交量非零而逐父/来源账缺失 ⇒ 缺账（Mismatch），
        //   不能因前三账为空就认作合法无账。
        var edgeCommittedTotal = 0m;
        foreach (var parentKey in parents)
        {
            edgeCommittedTotal += constraints.SharedSupplyCommittedByEdge.GetValueOrDefault((parentKey, childKey));
        }

        if (byParentSource.Count == 0)
        {
            return committedTotal <= Tolerance && !hasSourceLedger && edgeCommittedTotal <= Tolerance
                ? ReadySourceStatus.NoLedger
                : ReadySourceStatus.LedgerMismatch;
        }

        // 有逐父明细却没有来源总账：明细合计、子件总消费或边提交量非 0 同样是缺账。
        if (!hasSourceLedger)
        {
            return detailTotal > Tolerance || committedTotal > Tolerance || edgeCommittedTotal > Tolerance
                ? ReadySourceStatus.LedgerMismatch
                : ReadySourceStatus.NoLedger;
        }

        var timelineCapacity = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var e in timeline)
        {
            timelineCapacity[e.SourceId] = timelineCapacity.GetValueOrDefault(e.SourceId) + e.Qty;
        }

        var allSources = new HashSet<string>(bySource.Keys, StringComparer.Ordinal);
        foreach (var key in detailBySource.Keys) allSources.Add(key);

        foreach (var source in allSources)
        {
            var sourceTotal = bySource.GetValueOrDefault(source);
            var detailSum = detailBySource.GetValueOrDefault(source);

            // 以下三条与 own-footprint 的两条同属**账本错位**（0号位 v1.47 §2.2 三分类的第三类），
            //   独立计数 ⇒ 与「已知不足」「时间未知」走不同出口。
            if (Math.Abs(sourceTotal - detailSum) > Tolerance) { ledgerMismatchEdges++; return ReadySourceStatus.LedgerMismatch; }   // 来源总账与逐父明细错位
            if (!timelineCapacity.TryGetValue(source, out var capacity)) { ledgerMismatchEdges++; return ReadySourceStatus.LedgerMismatch; }   // 来源已不在当前 timeline
            if (sourceTotal > capacity + Tolerance) { ledgerMismatchEdges++; return ReadySourceStatus.LedgerMismatch; }             // 超出真实事件容量
        }

        var bySourceTotal = 0m;
        foreach (var v in bySource.Values) bySourceTotal += v;
        if (Math.Abs(bySourceTotal - committedTotal) > Tolerance) { ledgerMismatchEdges++; return ReadySourceStatus.LedgerMismatch; }

        // 逐边合法性：歧义判定已前移到方法开头（先于 EmptyTimeline/NoLedger）。
        foreach (var parentKey in parents)
        {
            var pair = (Parent: parentKey, Child: childKey);
            var edge = constraints.CrossMaterialEdges[pair][0];
            if (edge.RequiredQty <= 0m) continue;   // 与旧口径一致：0/负必要量不注记

            // 0号位 v2.23 §2.2：`逐父边提交量 = 该父的来源明细合计`。
            //   对不上 ⇒ 说明四账里有一本漏写，整段退回前缀口径，不用错位的账算时点。
            var edgeCommitted = constraints.SharedSupplyCommittedByEdge.GetValueOrDefault(pair);
            var parentDetail = 0m;
            foreach (var kv in byParentSource)
            {
                if (string.Equals(kv.Key.Parent, parentKey, StringComparison.Ordinal)) parentDetail += kv.Value;
            }
            if (Math.Abs(edgeCommitted - parentDetail) > Tolerance) { ledgerMismatchEdges++; return ReadySourceStatus.LedgerMismatch; }

            // 0号位 v2.24 §2.2 / v2.29 §2.4：**必要量不得只取自台账**。
            //   「实际必要量必须独立从合法已落批的原始需求份额/实际真实边推导，核明细足量。
            //    **合法只落 20/U30 时才需要 20，而不是账上记 20 就算合法**。」
            //   v2.29 §2.4 点名旧写法 `edgeCommitted>0 && edgeCommitted<RequiredQty ? edgeCommitted
            //   : RequiredQty` 是「账上记多少就算多少」的镜像，并要求核「**未取得 landed 的回退**」。
            //   ⇒ 有 landed ⇒ 用它（边需求封顶）；**没有 landed ⇒ 整条边需求**，
            //     不得再用 `edgeCommitted` 把它调小。
            //   ⚠ 正数下限：极端比值（landed 极小 / parentQty 极大）会让 fraction 下溢为 0 ⇒
            //     required = 0 ⇒「永远齐套」；0/负一律按「无 landed」处理。
            var landedRequiredValue = 0m;
            if (landedRequiredByEdge is not null
                && landedRequiredByEdge.TryGetValue(pair, out var landedRequired))
            {
                landedRequiredValue = landedRequired;
            }
            var required = SharedSupplyLedger.RequiredQtyForEdge(edge.RequiredQty, landedRequiredValue);

            // ── 0号位 v2.24 §2.2（2026-12-08）：齐套时点必须按**本父件的真实足迹**求 ──
            //   旧实现用 `AvailableAfterOthers` + `EarliestReach`：在「A 真实绑定 S2=40@T2、S1 空 40@T1」
            //   的形态下，会把 A 按 S1 提前到 T1 —— **账上仍是 S2，时间却按 S1 走**，四账与结果当场分叉。
            //   逐来源份额才是「谁占着哪一笔事件」的唯一事实，因此：
            //     · 取本父件在各来源上已提交的份额；
            //     · 按事件时间累计，首次 ≥ required 的时点即齐套时点；
            //     · 本父件足迹合计 < required ⇒ **账本漏扣**（0号位 反例①：已落50/账20），
            //       如实上报，不拿别人的份额凑数、也不假装算得出。
            // 时点只认**本父件足迹**；池子可用量仅用于「已知不足 vs 不可判」的分类：
            //   连最乐观的池子都凑不够 ⇒ 数量事实已可判不足；池子都没有事件 ⇒ 不可判。
            //   （2026-12-09 审查 LOW：抽成共用方法 —— 失败报文此前用**池口径**求 reached，
            //     与这里的本父足迹判据不同源，会出现「报文说池子够、判定说本父没份」。）
            if (!TryComputeParentOwnReach(timeline, byParentSource, parentKey, required, Tolerance,
                    out var reachedAt, out var ownTotal, out _))
            {
                // 0号位 v1.47 §2.2 鉴别反例③：**账本错位**（来源失效 / 超容量）必须与
                //   「已知不足」「时间未知」走**不同出口**，不能混成同一个 false。
                ledgerMismatchEdges++;
                return ReadySourceStatus.LedgerMismatch;
            }
            var available = SharedSupplyLedger.AvailableAfterOthers(
                ledgerIndex, childKey, parentKey, timeline);

            // 余额凑不够 ⇒ 不注记时点（调用方按 max(子件完工)+lag 保守处理），
            //   但**必须区分两种情形**（0号位 v2.23 §2.2）：
            //     · 已知不足：有可入账供给事件、合计 < 本边必要量 ⇒ 数量事实已可判不足
            //       （该父件在真实供给下拿不到这份量，应局部拒绝 / 计真实 U）；
            //     · 不可判：台账里没有任何可用供给事件（LT-only / 时间未知）⇒ 只能保守下界。
            //   本方法只**分类上报**，不在压实/校验里直接改判 —— 拒绝通道需 0号位 定（见回执）。
            if (reachedAt is null)
            {
                // 本父件有足迹但不足 necessary ⇒ **账本漏扣**（0号位 v2.24 §2.2 反例①）。
                //   按真实足迹如实上报（必要量/足迹），不拿别家的可用量替它凑数、也不糊成「不可判」。
                if (ownTotal > 0m)
                {
                    knownInsufficient?.Add((parentKey, childKey, required, ownTotal));
                    continue;
                }

                var availableTotal = 0m;
                foreach (var ev in available) availableTotal += ev.Qty;

                if (available.Count > 0 && availableTotal + Tolerance < required)
                {
                    knownInsufficient?.Add((parentKey, childKey, required, availableTotal));
                }
                else
                {
                    undecidableEdges++;
                }
                continue;
            }

            ready[pair] = reachedAt.Value.AddMinutes((double)edge.LagMinutes);
        }

        return ReadySourceStatus.Ok;
    }

    private static void RepairCrossMaterialInversions(
        List<FinalTaskDraft> tasks,
        DomainSolveRequest request,
        ConstraintContext constraints,
        int maxRepairs = MaxCrossMaterialRepairs)
    {
        if (tasks.Count == 0 || constraints.CrossMaterialParentToChildren.Count == 0)
        {
            return;
        }

        // ── 2026-12-01（0号位 v2.4 §1 P0 纠偏）：**改为「复用既有合法找槽，找不到就不修」** ──
        //   原实现只按 delta 平移时间、不按 Calendar WORK 重找槽（会把 Task 放到非工作时间），
        //   冲突只扫一次、不检查不可移动身份与 Setup 两侧邻接。0号位 判其「不能作为最终合格求解机制」。
        //   本版逐字对齐其要求：
        //     · 后移必须经既有 `SetupOptimizer.FindSlotWithDynamicSetup` → `PhaseFourLocalRepair.FindForwardSlot`（吃资源日历）；
        //     · 任一 Task 属不可移动（`IdentifyImmovableTasks`）或找不到合法槽 ⇒ **该父件整体放弃、一处不改**；
        //     · 不改数量/份额/未排判定，不放宽 DEPORD，**保留原硬校验**：未修的违例仍由
        //       `CheckTaskDependencies` 判技术失败（诚实失败，不假造成功）；
        //     · 只处理直接父件；级联祖先由后续轮次重建占用后处理（上限 4 轮）。
        var immovable = PhaseFourLocalRepair.IdentifyImmovableTasks(request, tasks);

        var byDemand = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var i = 0; i < tasks.Count; i++)
        {
            var t = tasks[i];
            if (string.IsNullOrEmpty(t.SourceDraftId)) continue;
            if (!byDemand.TryGetValue(t.SourceDraftId, out var dl))
                byDemand[t.SourceDraftId] = dl = new List<int>();
            dl.Add(i);
        }
        foreach (var kv in byDemand)
            kv.Value.Sort((a, b) => tasks[a].PlannedStartTime.CompareTo(tasks[b].PlannedStartTime));

        // ── 2026-12-03（v1.31 §5）：**LT-only 子件在本补偿通道也要闭合** ──
        //   旧实现 `continue` 跳过「无 Task 子件」⇒ 真实 LT-only 边等于没算；
        //   现在：无 Task 时取 `StageTimingNodeBuilder` 的**可信**预计完成时间
        //   （有阈值 Stage 用阈值时点），不可信/无事实仍跳过（不猜、不假回落）。
        //   `Build` 会追加追溯注记 ⇒ 用 watermark 回滚，避免与后续正式那一次重复。
        // 2026-12-10：只给**无任务的子件**（LT-only）建时序，避免 15 万需求全量构建（实测 883 秒）。
        var leadTimeOnlyKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var kv in constraints.CrossMaterialParentToChildren)
        {
            foreach (var childKey in kv.Value)
            {
                if (!string.IsNullOrEmpty(childKey)
                    && !string.Equals(childKey, kv.Key, StringComparison.Ordinal)
                    && !byDemand.ContainsKey(childKey))
                {
                    leadTimeOnlyKeys.Add(childKey);
                }
            }
        }

        Dictionary<string, DemandCompletionFact>? leadTimeOnly = null;
        var traceWatermarkForLt = constraints.TraceNotes.Count;
        bool TryGetLeadTimeOnlyEnd(string key, out DateTime end)
        {
            if (leadTimeOnly is null)
            {
                leadTimeOnly = new Dictionary<string, DemandCompletionFact>(StringComparer.Ordinal);
                List<DemandCompletionFact> facts;
                try
                {
                    var swBuild = System.Diagnostics.Stopwatch.StartNew();
                    facts = StageTimingNodeBuilder.Build(
                        request, constraints, tasks,
                        leadTimeOnlyKeys.Count == 0 ? null : leadTimeOnlyKeys);
                    swBuild.Stop();
                    AddBreakdown("StageTimingBuild", swBuild.Elapsed.TotalMilliseconds);
                }
                finally
                {
                    if (constraints.TraceNotes.Count > traceWatermarkForLt)
                    {
                        constraints.TraceNotes.RemoveRange(
                            traceWatermarkForLt, constraints.TraceNotes.Count - traceWatermarkForLt);
                    }
                }

                foreach (var f in facts)
                {
                    if (!string.IsNullOrEmpty(f.LogicalDemandKey))
                    {
                        leadTimeOnly[f.LogicalDemandKey] = f;
                    }
                }
            }

            if (leadTimeOnly.TryGetValue(key, out var fact)
                && fact.CompletionTimeCertain == true
                && fact.TerminalFinalDraftId is null)
            {
                end = !string.IsNullOrWhiteSpace(fact.RequiredStageCode)
                      && fact.RequiredStageCompletionTime is DateTime threshold
                    ? threshold
                    : fact.CompletionTime;
                return true;
            }

            end = default;
            return false;
        }

        // ── 0号位 v2.16 §3：越序判定改用**共享供给台账**（必要量阈值达成时点 + 适用 LT）──
        //   与 P2/P4 同一语义；台账给不出时该边仍按 max(子件完工)+lag（保守，且由硬校验兜底）。
        // 0号位 v2.29 §2.4：带出「账口径不可证」的子件 —— 拿不到可证明必要份额时**不做不安全移动**。
        var swLedgerSub = System.Diagnostics.Stopwatch.StartNew();
        var ledgerReady = ComputeLedgerReadyTimes(request, tasks, constraints, out var refusedChildren);
        swLedgerSub.Stop();
        AddBreakdown("ComputeLedgerReady", swLedgerSub.Elapsed.TotalMilliseconds);

        var repaired = 0;
        // 拒修按**需求键去重**计数：同一父件可能在多个 pass 重复失败，不能按轮次累加成“多个父件”。
        var refusedKeys = new HashSet<string>(StringComparer.Ordinal);
        for (var pass = 0; pass < 4; pass++)
        {
            // 每轮重建占用：上一轮已落位的 Task 必须被本轮看见，否则会二次占用同一槽。
            var swOcc = System.Diagnostics.Stopwatch.StartNew();
            var occupancy = PhaseFourLocalRepair.BuildResourceOccupancy(tasks, constraints);
            swOcc.Stop();
            AddBreakdown("BuildOccupancy", swOcc.Elapsed.TotalMilliseconds);

            var swEdges = System.Diagnostics.Stopwatch.StartNew();
            var any = false;
            var passEdges = 0;
            var passViolations = 0;
            var passReplans = 0;
            var passReplanMs = 0.0;

            foreach (var kv in constraints.CrossMaterialParentToChildren)
            {
                var parentKey = kv.Key;
                if (string.IsNullOrEmpty(parentKey)) continue;
                if (!byDemand.TryGetValue(parentKey, out var parentIdx) || parentIdx.Count == 0) continue;

                // 每个父件只算一次：取全部子件需求的 max(完工 + lag)。
                DateTime requiredStart = DateTime.MinValue;
                var unprovable = false;
                foreach (var childKey in kv.Value)
                {
                    if (string.IsNullOrEmpty(childKey)
                        || string.Equals(childKey, parentKey, StringComparison.Ordinal)) continue;

                    DateTime childEnd;
                    if (byDemand.TryGetValue(childKey, out var childIdx) && childIdx.Count > 0)
                    {
                        childEnd = DateTime.MinValue;
                        foreach (var i in childIdx)
                            if (tasks[i].PlannedEndTime > childEnd) childEnd = tasks[i].PlannedEndTime;
                        if (childEnd == DateTime.MinValue) continue;
                    }
                    else
                    {
                        // 无真实 Task 的合法 LT-only 子件：用可信 StageTiming 的预计完成时间；
                        // 不可信/无事实 ⇒ 不把它当可用供给（保持原未闭合，交硬校验）。
                        if (!TryGetLeadTimeOnlyEnd(childKey, out childEnd)) continue;
                    }

                    DateTime need;
                    if (ledgerReady.TryGetValue((parentKey, childKey), out var ledgerTime))
                    {
                        // 台账：累计供给首次 ≥ 该边必要量的时点 + 适用 LT（可早于全量完工）。
                        need = ledgerTime;
                    }
                    else if (refusedChildren.Contains(childKey))
                    {
                        // ── 0号位 v2.29 §2.4：**不可得则不做不安全移动** ──
                        //   该子件账口径不可证（错账 / 边身份未知 / 时间未知）⇒ 不能拿
                        //   `childEnd + lag` 兜底推出一个「必要时点」去移动父件：那是不可证的移动。
                        //   整父件本轮不修，保留合法事实，由硬门禁如实失败。
                        unprovable = true;
                        break;
                    }
                    else
                    {
                        var lag = TimeSpan.Zero;
                        if (constraints.CrossMaterialLagMinutes.TryGetValue((parentKey, childKey), out var lagMin))
                            lag = TimeSpan.FromMinutes((double)lagMin);
                        need = childEnd + lag;
                    }

                    if (need > requiredStart) requiredStart = need;
                }
                if (unprovable)
                {
                    refusedKeys.Add(parentKey);   // 与「找不到合法槽」同出口：不移动、不假造
                    continue;
                }
                if (requiredStart == DateTime.MinValue) continue;

                var parentStart = DateTime.MaxValue;
                foreach (var i in parentIdx)
                    if (tasks[i].PlannedStartTime < parentStart) parentStart = tasks[i].PlannedStartTime;
                passEdges++;
                if (parentStart >= requiredStart) continue;
                passViolations++;

                passReplans++;
                var swReplanOne = System.Diagnostics.Stopwatch.StartNew();
                var replanOk = TryReplanDemandAfter(tasks, request, constraints, occupancy, immovable, parentIdx, requiredStart);
                swReplanOne.Stop();
                passReplanMs += swReplanOne.Elapsed.TotalMilliseconds;
                if (replanOk)
                {
                    any = true;
                    repaired++;
                    // ── 2026-12-03（v1.31 §5 已证缺陷）：**刚落位的父件必须立即并入占用视图** ──
                    //   旧实现每 pass 只建一次 occupancy，同一 pass 内后续父件看不到前一个的新占用
                    //   ⇒ 两个父件在「旧占用之外的首个空槽」上会**同时**选中同一段。
                    //   重建次数受 `MaxCrossMaterialRepairs` 上限约束，代价有界。
                    var swRebuild = System.Diagnostics.Stopwatch.StartNew();
                    occupancy = PhaseFourLocalRepair.BuildResourceOccupancy(tasks, constraints);
                    constraints.ProductTimeline = ResourceProductTimeline.FromTasks(tasks);
                    swRebuild.Stop();
                    AddBreakdown("RebuildAfterRepair", swRebuild.Elapsed.TotalMilliseconds);
                    if (repaired >= maxRepairs) break;
                }
                else
                {
                    // 不能安全落位 ⇒ 一处不改。该违例仍由原硬校验判技术失败。
                    refusedKeys.Add(parentKey);
                }
            }

            swEdges.Stop();
            SolveProgressReporter.Report("XR", $"Pass{pass + 1}", passEdges, passViolations,
                $"replans={passReplans} replanMs={passReplanMs:F0} edgeLoopMs={swEdges.Elapsed.TotalMilliseconds:F0}");
            AddBreakdown("TryReplan", passReplanMs);
            AddBreakdown("EdgeLoopOther", Math.Max(0, swEdges.Elapsed.TotalMilliseconds - passReplanMs));

            if (!any || repaired >= maxRepairs) break;
            foreach (var kv in byDemand)
                kv.Value.Sort((a, b) => tasks[a].PlannedStartTime.CompareTo(tasks[b].PlannedStartTime));
        }

        if (repaired > 0 || refusedKeys.Count > 0)
        {
            var capped = repaired >= maxRepairs;
            constraints.TraceNotes.Add(new SolveTraceNote
            {
                Key = "(p5-cross-material-repair)",
                ReasonCode = capped
                    ? "P5_CROSS_MATERIAL_REPAIR_CAPPED"
                    : (refusedKeys.Count > 0 ? "P5_CROSS_MATERIAL_REPAIR_PARTIAL" : "P5_CROSS_MATERIAL_REPAIR"),
                Level = (capped || refusedKeys.Count > 0) ? "Error" : "Warning",
                Message = $"Phase5 入口跨物料校正：经既有找槽安全后移 {repaired} 个父件；"
                          + $"{refusedKeys.Count} 个父件无法安全落位（不可移动/无合法日历槽）⇒ **保持原样**，"
                          + (capped ? $"**已触及技术上限 {maxRepairs}，剩余违例未处理**；" : string.Empty)
                          + "由原硬校验按 DEPORD 判技术失败。"
                          + "本次只经既有找槽重排时间，未改数量/份额/未排判定，未放宽任何硬约束。"
            });
        }
    }

    /// <summary>
    /// 把某父件需求的全部 Task 按**既有合法找槽**重排到 <paramref name="requiredStart"/> 之后。
    /// 任一 Task 不可移动、或找不到合法日历槽 ⇒ 返回 false 且**一处不改**（原子性）。
    /// </summary>
    private static bool TryReplanDemandAfter(
        List<FinalTaskDraft> tasks,
        DomainSolveRequest request,
        ConstraintContext constraints,
        Dictionary<int, List<TimeWindow>> occupancy,
        HashSet<string> immovable,
        List<int> demandIdx,
        DateTime requiredStart)
    {
        var proposed = new List<(int Pos, DateTime Start, DateTime End, decimal? Setup, string? SetupSource)>(demandIdx.Count);

        // ── 2026-12-03（v1.31 §5）：按**真实 Routing DAG** 分层，不再单 cursor 机械串行 ──
        //   同一需求的独立工序（DAG 上无可达路径）可同刻并行；有依赖的工序仍取前驱完工。
        //   同资源/同槽冲突由**局部占用视图**逐落位更新兜住（失败不回写调用方占用）。
        var localOcc = occupancy.ToDictionary(
            kv => kv.Key, kv => new List<TimeWindow>(kv.Value));

        var preds = new Dictionary<int, List<int>>();
        var indeg = new Dictionary<int, int>();
        foreach (var pos in demandIdx) indeg[pos] = 0;

        foreach (var dep in request.RoutingDependencies ?? Array.Empty<RoutingDependency>())
        {
            if (dep is null || !dep.IsActive) continue;
            if (dep.MaterialId != tasks[demandIdx[0]].MaterialId) continue;

            foreach (var posTo in demandIdx)
            {
                var to = tasks[posTo];
                if (!string.Equals(to.OperationCode, dep.ToOperationCode, StringComparison.Ordinal)) continue;
                if (!string.Equals(to.RouteCode, dep.RouteCode, StringComparison.Ordinal)) continue;
                if (to.PathId != dep.PathId) continue;

                foreach (var posFrom in demandIdx)
                {
                    var from = tasks[posFrom];
                    if (!string.Equals(from.OperationCode, dep.FromOperationCode, StringComparison.Ordinal)) continue;
                    if (!string.Equals(from.RouteCode, dep.RouteCode, StringComparison.Ordinal)) continue;
                    if (from.PathId != dep.PathId) continue;
                    if (posFrom == posTo) continue;

                    if (!preds.TryGetValue(posTo, out var pl)) preds[posTo] = pl = new List<int>();
                    if (pl.Contains(posFrom)) continue;
                    pl.Add(posFrom);
                    indeg[posTo]++;
                }
            }
        }

        // Kahn：入度 0 的按原需求内顺序出队（稳定），保证可复现。
        var order = new List<int>(demandIdx.Count);
        var ready = new Queue<int>(demandIdx.Where(p => indeg[p] == 0));
        var successors = new Dictionary<int, List<int>>();
        foreach (var kv in preds)
        {
            foreach (var p in kv.Value)
            {
                if (!successors.TryGetValue(p, out var sl)) successors[p] = sl = new List<int>();
                sl.Add(kv.Key);
            }
        }
        while (ready.Count > 0)
        {
            var p = ready.Dequeue();
            order.Add(p);
            if (!successors.TryGetValue(p, out var next)) continue;
            foreach (var s in next)
            {
                if (--indeg[s] == 0) ready.Enqueue(s);
            }
        }

        // 有环/依赖未闭合 ⇒ 不据此并行，退回原「按开始时间串行」的保守顺序。
        if (order.Count != demandIdx.Count)
        {
            order = new List<int>(demandIdx);
        }

        var floors = demandIdx.ToDictionary(p => p, _ => requiredStart);
        var hasDag = preds.Count > 0;

        foreach (var pos in order)
        {
            var task = tasks[pos];

            // 不可移动（锁定/外域）：不得整体平移。
            if (immovable.Contains(task.FinalDraftId))
            {
                LastReplanRefusal = $"IMMOVABLE {task.SourceDraftId}/{task.StageCode}/{task.OperationCode} "
                                    + $"res={task.ResourceId} [{task.PlannedStartTime:O},{task.PlannedEndTime:O}]";
                return false;
            }

            var floor = hasDag ? floors[pos] : requiredStart;
            var duration = task.EffectiveProcessMinutes is decimal eff
                ? TimeSpan.FromMinutes((double)eff)
                : task.PlannedEndTime - task.PlannedStartTime;

            DateTime end;
            DateTime start;
            decimal? setupMinutes = null;
            string? setupSource = null;

            if (task.ResourceId is not int rid)
            {
                // 非资源 Task 不占槽：只受 DAG 前驱约束。
                start = floor;
                end = start + duration;
            }
            else
            {
                var dept = SetupOptimizer.LookupDepartment(
                    constraints.DepartmentByMaterialStage, task.MaterialId, task.StageCode);

                var found = SetupOptimizer.FindSlotWithDynamicSetup(
                    floor, duration, rid, task.OperationCode, dept, task.StageCode, task.MaterialId,
                    constraints.ProductTimeline, constraints.SetupExactRules, constraints.SetupDefaultRules,
                    (f, total) => PhaseFourLocalRepair.FindForwardSlot(
                        f, total, rid, constraints, localOcc, request.PlanningEnd));

                if (!found.HasValue)
                {
                    // 诊断：局部占用里该资源已有多少段、floor 之后最大空档有多大（判断是"真没窗"还是"检索漏"）。
                    var occCount = localOcc.TryGetValue(rid, out var occList) ? occList.Count : 0;
                    var maxGapMin = 0.0;
                    var cursor = floor;
                    if (localOcc.TryGetValue(rid, out var sorted))
                    {
                        foreach (var w in sorted.Where(w => w.End > cursor).OrderBy(w => w.Start))
                        {
                            if (w.Start > cursor)
                            {
                                var gap = (w.Start - cursor).TotalMinutes;
                                if (gap > maxGapMin) maxGapMin = gap;
                            }
                            if (w.End > cursor) cursor = w.End;
                        }
                    }
                    var tailGap = (request.PlanningEnd - cursor).TotalMinutes;
                    if (tailGap > maxGapMin) maxGapMin = tailGap;

                    // 再与**资源日历**求交：日历内未被占用、且 ≥ duration 的最大连续空档。
                    var maxCalFreeMin = 0.0;
                    if (constraints.ResourceCalendars.TryGetValue(rid, out var cal))
                    {
                        var occ = localOcc.TryGetValue(rid, out var o2) ? o2 : new List<TimeWindow>();
                        foreach (var win in cal.Where(w => w.End > floor).OrderBy(w => w.Start))
                        {
                            var segStart = win.Start > floor ? win.Start : floor;
                            foreach (var o in occ.Where(o => o.End > segStart && o.Start < win.End).OrderBy(o => o.Start))
                            {
                                if (o.Start > segStart)
                                {
                                    var free = (o.Start - segStart).TotalMinutes;
                                    if (free > maxCalFreeMin) maxCalFreeMin = free;
                                }
                                if (o.End > segStart) segStart = o.End;
                            }
                            var tail = (win.End - segStart).TotalMinutes;
                            if (tail > maxCalFreeMin) maxCalFreeMin = tail;
                        }
                    }

                    LastReplanRefusal = $"NO_SLOT {task.SourceDraftId}/{task.StageCode}/{task.OperationCode} "
                                        + $"res={rid} floor={floor:O} durationMin={duration.TotalMinutes:F1} "
                                        + $"occSegments={occCount} maxGapMin={maxGapMin:F1} "
                                        + $"maxCalFreeMin={maxCalFreeMin:F1} "
                                        + $"planningEnd={request.PlanningEnd:O}";
                    return false;   // 日历内没有合法槽 ⇒ 不修
                }

                var setup = TimeSpan.FromMinutes((double)found.Value.SetupMinutes);
                start = found.Value.Slot.Start + setup;
                end = found.Value.Slot.End;
                setupMinutes = found.Value.SetupMinutes;
                setupSource = SetupOptimizer.SetupOutcomeToSource(found.Value.Resolution.Outcome);

                // 局部占用：后续兄弟工序（含同资源）必须看见本段，避免同槽双占。
                if (!localOcc.TryGetValue(rid, out var localList))
                    localOcc[rid] = localList = new List<TimeWindow>();
                localList.Add(new TimeWindow(found.Value.Slot.Start, found.Value.Slot.End));
            }

            proposed.Add((pos, start, end, setupMinutes, setupSource));

            if (hasDag && successors.TryGetValue(pos, out var succList))
            {
                foreach (var s in succList)
                {
                    if (end > floors[s]) floors[s] = end;
                }
            }
        }

        // 全部成功才落盘（原子应用）。
        foreach (var p in proposed)
        {
            var t = tasks[p.Pos];
            tasks[p.Pos] = p.Setup is decimal sm
                ? CloneTaskWithTimes(t, p.Start, p.End, sm, p.SetupSource)
                : CloneTaskWithTimes(t, p.Start, p.End);
        }
        return true;
    }

    /// <summary>
    /// 完整克隆（**30 个字段逐一拷贝**）。⚠ 与 <see cref="WithSetupAndTimes"/> 不同：
    /// 后者漏拷 `IsCriticalPath` / `Duration`，本方法不得沿用其口径，否则关键路径标记与工时会被静默清零。
    /// </summary>
    /// <summary>
    /// 克隆任务并写入新时间；`setupMinutes`/`setupSource` 给出时**必须真正落账**（v2.11 §5）。
    /// <para>可见性 `internal` 仅为让 `LPS.APS.Tests` 对「新 Setup 被忽略」做回归锁；生产调用方只有本文件两处。</para>
    /// </summary>
    internal static FinalTaskDraft CloneTaskWithTimes(FinalTaskDraft task, DateTime newStart, DateTime newEnd,
        decimal? setupMinutes = null, string? setupSource = null)
        => new()
        {
            FinalDraftId = task.FinalDraftId,
            SourceDraftId = task.SourceDraftId,
            MaterialId = task.MaterialId,
            FactoryId = task.FactoryId,
            StageCode = task.StageCode,
            OperationCode = task.OperationCode,
            OperationSeq = task.OperationSeq,
            TaskType = task.TaskType,
            IsCriticalPath = task.IsCriticalPath,
            ResourceId = task.ResourceId,
            ResourceCode = task.ResourceCode,
            RouteCode = task.RouteCode,
            PathId = task.PathId,
            Quantity = task.Quantity,
            PlannedProcessQty = task.PlannedProcessQty,
            UOM = task.UOM,
            PlannedStartTime = newStart,
            PlannedEndTime = newEnd,
            // 2026-12-02（0号位 v2.11 §5）：**新 Setup 必须真正落账**。
            //   旧实现写死 `task.SetupTime`，调用方（L3228）传入的新合法找槽 Setup 被静默丢弃
            //   ⇒ SetupSource/占用与真实资源时间轴失真。缺省值仍回落到原任务。
            SetupTime = setupMinutes ?? task.SetupTime,
            EffectiveProcessMinutes = task.EffectiveProcessMinutes,
            Duration = task.Duration,
            SetupSource = setupSource ?? task.SetupSource,
            Priority = task.Priority,
            IsVirtual = task.IsVirtual,
            ExecutionBatchDraftKey = task.ExecutionBatchDraftKey,
            ContinuationKey = task.ContinuationKey,
            StageExecutionBatchDraftKey = task.StageExecutionBatchDraftKey,
            StageExecutionBatchQty = task.StageExecutionBatchQty,
            ExistingMESPlanReleaseId = task.ExistingMESPlanReleaseId,
            ExecutionLockId = task.ExecutionLockId
        };

    /// <summary>序列优化回写：重建 FinalTaskDraft（新时间 + 新 Setup，其余字段原样保留）。</summary>
    private static FinalTaskDraft WithSetupAndTimes(FinalTaskDraft task, DateTime newStart, DateTime newEnd, decimal setupMinutes, string? setupSource)
        => new FinalTaskDraft
        {
            FinalDraftId = task.FinalDraftId,
            SourceDraftId = task.SourceDraftId,
            MaterialId = task.MaterialId,
            FactoryId = task.FactoryId,
            StageCode = task.StageCode,
            OperationCode = task.OperationCode,
            OperationSeq = task.OperationSeq,
            TaskType = task.TaskType,
            ResourceId = task.ResourceId,
            ResourceCode = task.ResourceCode,
            RouteCode = task.RouteCode,
            PathId = task.PathId,
            Quantity = task.Quantity,
            PlannedProcessQty = task.PlannedProcessQty,
            UOM = task.UOM,
            PlannedStartTime = newStart,
            PlannedEndTime = newEnd,
            // Duration-1（**最易漏的一类**）：序列优化只重算 Setup 与时间，**不动加工时长** ⇒ 原样前推
            EffectiveProcessMinutes = task.EffectiveProcessMinutes,
            SetupTime = setupMinutes,
            SetupSource = setupSource,   // SetupSource 填充：序列优化重算命中类型 → 大写 5 值（2号位 原样落库）
            Priority = task.Priority,
            IsVirtual = task.IsVirtual,
            // v1.6 §1：重建 Task 必须逐字带走身份键（漏拷 = 下游静默丢执行批/连续份额身份）
            ExecutionBatchDraftKey = task.ExecutionBatchDraftKey,
            ContinuationKey = task.ContinuationKey,
            StageExecutionBatchDraftKey = task.StageExecutionBatchDraftKey,
            StageExecutionBatchQty = task.StageExecutionBatchQty,
            ExistingMESPlanReleaseId = task.ExistingMESPlanReleaseId,
            ExecutionLockId = task.ExecutionLockId
        };

    /// <summary>
    /// P1-02 性能加固：Phase5 任务集合三重索引（按需求键 / 按资源 / 按同 PI 连续-自由分组），
    /// 消除 CompactGaps 与 OptimizeSegment 中每 Task 的全表扫描（O(n²) → O(n·k)，10万 Task 标定前置）。
    /// FinalTaskDraft 为 init-only 不可变——移动重建后必须调 <see cref="Replace"/> 同步索引引用，
    /// 否则后续段/后续 Task 读到旧位置（正确性红线）。PI 归属经 FinalDraftId 反查（移动不改变该 Id）。
    /// </summary>
    private sealed class TaskIndex
    {
        /// <summary>SourceDraftId（需求键）→ 该需求全部 Task（多工序/Split 多件）。</summary>
        public Dictionary<string, List<FinalTaskDraft>> BySource { get; } = new();

        /// <summary>ResourceId → 该资源全部 Task（保序界/deadline 扫描用）。
        /// 仅登记非空资源 Task：非资源工序 Task（ResourceId=NULL）不占资源，不入资源桶（0号位 2026-09-22 裁决）。</summary>
        public Dictionary<int, List<FinalTaskDraft>> ByResource { get; } = new();

        /// <summary>PI → 连续份额 Task（P0-08 自由份额 floor 用）。</summary>
        public Dictionary<string, List<FinalTaskDraft>> ContinuationByPi { get; } = new();

        /// <summary>PI → 自由份额 Task（连续份额 deadline 用）。</summary>
        public Dictionary<string, List<FinalTaskDraft>> FreeByPi { get; } = new();

        // FinalDraftId → PI / 是否连续（Replace 时 O(1) 定位 PI 桶，避免全桶扫描）
        private readonly Dictionary<string, (string Pi, bool IsContinuation)> _piByDraftId = new();

        public static TaskIndex Build(List<FinalTaskDraft> tasks, Dictionary<string, LogicalProductionDemand> demandByKey)
        {
            var index = new TaskIndex();
            foreach (var t in tasks)
            {
                if (!index.BySource.TryGetValue(t.SourceDraftId, out var bySource))
                    index.BySource[t.SourceDraftId] = bySource = new List<FinalTaskDraft>();
                bySource.Add(t);

                // 非资源工序 Task（ResourceId=NULL）不占资源 → 不进资源桶（资源桶只承载真实资源占用语义）
                if (t.ResourceId is int rid)
                {
                    if (!index.ByResource.TryGetValue(rid, out var byResource))
                        index.ByResource[rid] = byResource = new List<FinalTaskDraft>();
                    byResource.Add(t);
                }

                if (demandByKey.TryGetValue(t.SourceDraftId, out var d) &&
                    !string.IsNullOrEmpty(d.ProductionInstructionNo))
                {
                    var pi = d.ProductionInstructionNo!;
                    var bucket = d.IsContinuation ? index.ContinuationByPi : index.FreeByPi;
                    if (!bucket.TryGetValue(pi, out var list))
                        bucket[pi] = list = new List<FinalTaskDraft>();
                    list.Add(t);
                    index._piByDraftId[t.FinalDraftId] = (pi, d.IsContinuation);
                }
            }
            return index;
        }

        /// <summary>Task 重建后同步换引用（FinalDraftId 不变，资源/需求/PI 归属均不变）。</summary>
        public void Replace(FinalTaskDraft oldTask, FinalTaskDraft newTask)
        {
            ReplaceIn(BySource, oldTask.SourceDraftId, oldTask, newTask);
            // 资源桶只含非空资源 Task（NULL 未登记 → 无桶可换引用）
            if (oldTask.ResourceId is int rid)
                ReplaceIn(ByResource, rid, oldTask, newTask);
            if (_piByDraftId.TryGetValue(oldTask.FinalDraftId, out var piInfo))
            {
                ReplaceIn(piInfo.IsContinuation ? ContinuationByPi : FreeByPi, piInfo.Pi, oldTask, newTask);
            }
        }

        private static void ReplaceIn<TKey>(Dictionary<TKey, List<FinalTaskDraft>> dict, TKey key,
            FinalTaskDraft oldTask, FinalTaskDraft newTask) where TKey : notnull
        {
            if (!dict.TryGetValue(key, out var list)) return;
            for (int i = 0; i < list.Count; i++)
            {
                if (ReferenceEquals(list[i], oldTask))
                {
                    list[i] = newTask;
                    return;
                }
            }
        }
    }

    /// <summary>
    /// 生成 AllocationTaskShare（追溯机制）
    /// 文档：§五 5.2
    /// P0-14修复（0号位严重Bug反馈）：只有末端Task记录净产出份额，串行前序通过TaskDependency追溯
    /// 闭合检查：Σ ShareQty = 该Allocation需制造的NetOutputQty
    /// P0-04/P0-05修复：接收 merge 血缘，闭合目标改为该 Allocation 下所有 Demand 的 NetOutputQty 之和，
    /// 并按末端Task的真实 Demand 构成归并（修复合批M:N与多切片闭合错误）。
    /// </summary>
    /// <summary>
    /// 生成 Allocation 份额（逐 `(AllocationSequence, 末端 Task)` 一行）。
    ///
    /// **闭合目标（甲式，N8-02 2026-10-17）**：`closureTarget = 该 Allocation 的声明量 Q − 该 Allocation 的未排量 U`。
    ///   等价于「已落定产出量 S 的账面对值」，但**不由份额自身反推** —— U 来自独立的未排清单
    ///   （`Compress` 组装），两条算路互相校验。
    ///
    /// ⚠ 为什么不是 `closureTarget = 声明量 Q`（2026-10-08 NEW-P0-01 后的旧口径）：
    ///   0号位 第二十轮 §三（原件 `APS_V1_20261017_致2号位第二十轮…v1.0.md:61`）逐字
    ///   「该等式**不能用声明应排 Q 强行补齐未落定 Task 份额**，也**不能反向抹去未排 U**」
    ///   ⇒ 旧口径正是「用声明 Q 强行补齐」⇒ **已被明文否定**。
    ///
    /// ⚠ 为什么不是 `closureTarget = Σ 末端 Task 构成量`（即 `totalContribution`）：
    ///   `GetTaskDemandComposition` 对**每个**末端 Task 都按其 `Quantity` 记满锚定 Demand 的份额，
    ///   故一个需求有**多条并行末端 Task**（同批多工序重叠 / 拆分后多末端）时 `Σ totalContribution > Q`
    ///   （实测 `3 vs 2`、`15 vs 10`、`2 vs 1`）⇒ 直接取该值会把份额**放大**。
    ///   （旧口径靠 `closureTarget = Q` 的**分摊比缩放**吸收这个重复；甲式下 U = 0 时 `closureTarget ≡ Q`
    ///    ⇒ 与旧口径**逐字等价，零回归**。）
    ///
    /// ⚠ 仍是**等式**、**不降为单侧不等式**（0号位 `:56` 继续认可 `AllocationQty = Σ AllocationTaskShare`）。
    /// </summary>
    private List<AllocationTaskShare> GenerateAllocationShares(
        List<FinalTaskDraft> tasks,
        List<(string TaskId, long AllocationSequence, string DemandKey, decimal Qty)> terminalContributions,
        DomainSolveRequest request,
        Dictionary<long, decimal> unscheduledQtyByAllocation)
    {
        var shares = new List<AllocationTaskShare>();

        // P0-05修复：该 Allocation 的**声明量** = 其下所有 Demand 的 NetOutputQty 之和（Q，不是闭合目标本身）
        var allocationTotalQty = request.LogicalProductionDemands
            .GroupBy(d => d.AllocationSequence)
            .ToDictionary(g => g.Key, g => g.Sum(d => d.NetOutputQty));

        // P0-05修复：展开每个末端Task的真实 (Demand, Qty) 构成（含 merge 血缘），按 Allocation 归并贡献
        // ── 2026-10-08 可重放性修复：**确定性任务排序键** ──
        //   背景（实测发现，非推测）：`FinalDraftId = Guid.NewGuid().ToString()`（Phase2/Phase4 共 5 处）
        //   ⇒ **每次运行都不同**。而下方份额分摊用 `OrderBy(x => x.TaskId)`（TaskId = FinalDraftId）
        //   决定「**哪一个 Task 吸收 3 位小数残差**」⇒ **同输入跑两次，份额落到的 Task 不同**。
        //   实测：同参两次求解，`T/S/U` 与 `ΣShare/ΣQty` 全部相同，但逐任务份额与业务签名 hash 不同。
        //   这与既有冻结预期冲突：`DeterministicRandom` 明示「同一 Run 重放 → 同一结果」；
        //   且 0号位 §十五 第 7 项要求「优化前后同输入、同输出业务结果一致性对照」——
        //   **不确定就无从对照**。故此处改用稳定业务复合键排序（**不改分摊公式、不改数量、不改 ΣShare**）。
        //   注：本修复只改变「残差归属哪个 Task」（量级 ≤ 0.001），不改变任何数量的总和。
        var taskSortKeys = tasks.ToDictionary(
            t => t.FinalDraftId,
            t => $"{t.SourceDraftId}|{t.StageCode}|{t.OperationCode}|{t.RouteCode}|{t.PathId}"
               + $"|{t.ExecutionBatchDraftKey}|{t.PlannedStartTime:O}|{t.PlannedEndTime:O}",
            StringComparer.Ordinal);

        // P0-05修复：按 Allocation 归并**末端 Task 贡献**（构成由 `BuildTerminalContributions` 统一产出，
        //   与 `Compress` 用的是同一次末端判定 —— 逻辑只有一份）。
        var contributions = terminalContributions
            .GroupBy(c => c.AllocationSequence);

        foreach (var allocGroup in contributions)
        {
            var allocationSeq = allocGroup.Key;
            // 该 Allocation 必须在声明集里（否则是异常数据）。
            if (!allocationTotalQty.ContainsKey(allocationSeq))
            {
                continue;
            }

            var taskQtys = allocGroup
                .GroupBy(c => c.TaskId)
                .Select(g => new { TaskId = g.Key, ContributionQty = g.Sum(c => c.Qty) })
                // 可重放性修复：按**稳定业务键**排序（原为随机 Guid 的 `TaskId`）。键缺失时回落 TaskId。
                .OrderBy(x => taskSortKeys.TryGetValue(x.TaskId, out var sortKey) ? sortKey : x.TaskId,
                         StringComparer.Ordinal)
                .ToList();

            if (taskQtys.Count == 0) continue;

            decimal totalContribution = taskQtys.Sum(x => x.ContributionQty);

            // ── N8-02 整改（2026-10-17，1号位）：闭合目标 = **甲式** `声明量 Q − 未排量 U` ──
            //
            //   本节原为「2026-10-08 复审 NEW-P0-01 整改：撤销『份额闭合目标 = `min(声明量, 落定量)`』」，
            //   即令 `closureTarget ≡ 声明量`、由「部分落定 ⇒ `ΣShare > Task.Quantity`」触发失败。
            //   **该口径已被 0号位 第二十轮 §三 推翻**（原件 `APS_V1_20261017_致2号位第二十轮…v1.0.md`）：
            //     · `:56` `AllocationQty = Σ AllocationTaskShare` 等式**不降为不等式**（继续认可）；
            //     · `:61` 「该等式**不能用声明应排 Q 强行补齐未落定 Task 份额**，也**不能反向抹去未排 U**」
            //            ⇒ **明文否定**原 `closureTarget = expectedQty`（那正是「用声明 Q 强行补齐」）；
            //     · `:61` `AllocationQty` 是**已构成正式 Allocation 的承接量**（≠ 声明量）；
            //     · `:63` 「在既有冻结约束下设计出口，**不要把实现困难重新提交为业务裁决**」。
            //   与 2号位《N8-02口径确认与UnscheduledQty落码 v1.0》§一／§三.2 一致：三量闭合
            //     `Σ ShareQty + Σ UnscheduledQty == Σ NetOutputQty`（逐 `AllocationSequence`）。
            //
            //   ⇒ `closureTarget = 声明量 Q − 未排量 U`（甲式）。`unscheduledQtyByAllocation` 由 `Compress`
            //     从**未排清单**组装（**不是**从份额反推）⇒ 与份额是**两条独立算路**，
            //     等式 `ΣShare + ΣU == ΣQ` 才有鉴别力。
            //     ⚠ 不是「把 AllocationQty 重定义成已排量」（那才是 NEW-P0-01）——`AllocationQty` 本就是承接量。
            //     ⚠ 也**不能**取 `closureTarget = totalContribution`：`GetTaskDemandComposition` 对**每个**末端
            //       Task 都按 `Quantity` 记满锚定 Demand 的份额 ⇒ 一个需求有**多条并行末端 Task**
            //       （同批多工序重叠 / 拆分后多末端）时 `totalContribution > Q`（实测 `3 vs 2`、`15 vs 10`、
            //       `2 vs 1`）⇒ 份额被**放大**。
            //
            //   ⚠ 仍**不降目标、不删硬校验**（0号位 红线「Phase5 硬校验不得删」）：
            //     · 等式 `AllocationQty = Σ Share` **仍是等式**（末位补差保证 Σ 恰等于 `closureTarget`）；
            //     · 「份额不能超过 Task 产出」由下方 `ValidateHardResult` **第 3 项**（`:2056`）**独立**把关
            //       —— U **漏记**时 `closureTarget` 偏高 ⇒ `ΣShare > Task.Quantity` ⇒ 该项失败；
            //     · 「未排量不得漏记」由下方 **第 1 项**三量等式 `ΣShare + ΣU == ΣQ`（`:2024`）把关 ——
            //       这是**收紧**（要求 U 也记对），不是放松。
            var closureTarget = allocationTotalQty[allocationSeq]
                - unscheduledQtyByAllocation.GetValueOrDefault(allocationSeq);
            if (closureTarget < 0m) closureTarget = 0m;

            // ── 2026-10-28 修复（PV190 run36 实跑：`Task 14b81910… 的 ShareQty <= 0: -0.4780`）──
            //   旧实现：非末位**逐条独立** `Math.Round(closureTarget * c / total, 3)`，再把
            //   **全部**舍入误差一次性压给排序末位的那个 Task（`closureTarget - Σ前 N−1`），**没有下界**。
            //   逐条量化的误差同号累加时（每条精确值都落在千分位 `.5` 上、被 ToEven 一致进位），
            //   前 N−1 条之和会**超过** `closureTarget` ⇒ 末位算出**负数** ⇒
            //   `ValidateHardResult` 第 2 项判失败 ⇒ **整个 Domain 26,203 个 Task 全废**
            //   （不是排不下，是硬校验一票否决）。可构造反例见
            //   `LPS.APS.Tests/Unit/AllocationShareResidualOverflowTests.cs`。
            //
            //   现在：**前缀累计量化** —— 量化的是「前 i 条的累计值」，不是每一条：
            //     · 任意前缀的漂移恒 ≤ 0.0005（旧实现是 ≤ 0.0005×i，i 越大越危险）；
            //     · 前缀精确值单调不减 ⇒ `Math.Round` 单调 ⇒ 每条份额恒 **≥ 0**，负数**不可达**；
            //     · 逐 Allocation 的 Σ 仍由末位补差**精确**闭合 ⇒ 不变量一条没放松（是收紧，不是放宽）。
            //
            //   ⚠ **不动**：分摊公式、闭合目标（甲式 `Q − U`）、`IsRatioOne` 判据、排序键、末位归属规则。
            //     变的只有「非末位各条怎么分摊那 0.0005 级残差」。
            //   ⚠ `allocatedSoFar` 就是旧的 `shares.Where(s => s.AllocationSequence == allocationSeq).Sum(…)`：
            //     同值，但从 O(n²) 降为 O(n)（`0` 份额不入表也不影响求和）。
            decimal exactCumulative = 0m;   // 精确前缀（**不量化**）
            decimal allocatedSoFar = 0m;    // 该 Allocation 已发份额之和
            var ratioIsOne = IsRatioOne(closureTarget, totalContribution);

            for (int i = 0; i < taskQtys.Count; i++)
            {
                var c = taskQtys[i];
                decimal shareQty;

                if (i == taskQtys.Count - 1)
                {
                    // 最后一个：补差，使 Σ 恰等于 `closureTarget`（消除 3 位小数舍入漂移）
                    shareQty = closureTarget - allocatedSoFar;
                }
                else if (ratioIsOne)
                {
                    // ── 2026-10-16 逐 Task 容差漂移修复（1号位）──
                    //   分摊比恰为 1（= 该 Allocation 全部落定）时，`closureTarget * c / totalContribution`
                    //   **恒等于 `c` 本身**，唯一偏差来自 `Math.Round(..., 3)`。而本 Allocation 的 Σ 已由
                    //   末位补差（上一分支）保证精确 ⇒ 这次舍入**不带来任何好处，只制造逐 Task 漂移**。
                    //
                    //   漂移闭式（依据 `GetTaskDemandComposition` `anchorQty = task.Quantity − mergedTotal`
                    //   ⇒ **一个 Task 的构成之和恒 = `task.Quantity`**）：
                    //     `ΣShare − Quantity = Σ_{非末位} δ − Σ_{末位} Σ_{i<末位} δ`，`δ = Math.Round(c,3) − c`，`|δ| ≤ 0.0005`
                    //   ⇒ 一个 Task 同时挂在 **≥2 个 Allocation** 上时 δ 累加，可越过下方
                    //     `ValidateHardResult` 第 3 项（`:2056`）的 `+0.001m` 容差 ⇒ **合法全排定被误判失败**。
                    //
                    //   实测（2号位《跨号位技术契约联合件 v1.1》§5.4，APS 真库只读）：135 个有份额 Task 中
                    //   **3 个** `ΣShare` 超 `Task.Quantity` **+0.0007**（`13.3340` vs `13.3333`；
                    //   `9.3340` vs `9.3333`），距 `0.001` 阈值**仅 1.4 倍余量** —— 真实发生，非理论风险。
                    //
                    //   ⇒ 精确比时**不量化**：两条不变量（逐 Allocation 的 Σ、逐 Task 的 Σ）**同时**归零。
                    //   ⚠ 只走 `==`（decimal 精确相等）⇒ 分摊比非 1 的一切情形**行为逐字不变**（零回归）。
                    shareQty = c.ContributionQty;
                }
                else if (totalContribution > 0)
                {
                    // 按**真实贡献占比**分摊 `closureTarget`（甲式闭合目标）。
                    // ⚠ N8-02 后本分支**不再恒不可达**：U > 0 时 `closureTarget < totalContribution`
                    //   ⇒ 分摊比 < 1，必须缩放 —— 这是「部分落定」的**正常路径**。
                    // ⚠ 2026-10-28：量化的对象由「本条份额」改为「**前缀累计份额**」（见本段开头注释）；
                    //   分摊公式本身**逐字未动**（仍是 `closureTarget * c / totalContribution`）。
                    exactCumulative += closureTarget * c.ContributionQty / totalContribution;
                    shareQty = Math.Round(exactCumulative, 3) - allocatedSoFar;
                }
                else
                {
                    shareQty = closureTarget / taskQtys.Count;
                }

                allocatedSoFar += shareQty;

                // 份额恰为 0 ⇒ 该 Task 对本 Allocation **不承载任何数量**（量化后确实没有可分的量）。
                //   `AllocationTaskShare` 是「Task 承担了该 Allocation 多少数量」的凭证，0 份额不构成凭证，
                //   且硬校验第 2 项（`ComponentQty <= 0`）会把 0 也算违规 ⇒ 不入表。
                //   ⚠ 这不是「丢数」：数量为 0，Σ 不受影响；逐 Allocation 的精确闭合仍由末位补差保证。
                if (shareQty == 0m)
                {
                    continue;
                }

                shares.Add(new AllocationTaskShare
                {
                    FinalDraftId = c.TaskId,
                    AllocationSequence = allocationSeq,
                    ComponentQty = shareQty
                });
            }
        }

        return shares;
    }

    /// <summary>
    /// 2026-10-27：判「分摊比 `closureTarget / totalContribution` **是否恰为 1**」。
    ///
    /// **为什么不能再用 decimal 精确 `==`**（2026-10-16 那次修复的判据）：
    ///   `totalContribution` 与 `closureTarget` 是**两条独立算路**——
    ///     · `closureTarget` ← `allocationTotalQty` ← 直接对 `d.NetOutputQty` 求和（**没做除法**）；
    ///     · `totalContribution` ← `GetTaskDemandComposition` 把需求量**摊到各个 Task** 后再求和。
    ///   需求量一旦除不尽（`133/3 = 44.3333…`），摊完再累加就带十进制表示残渣。
    ///   PV190 实跑（2026-10-27 全程档）实测：`closureTarget = 266.0000000000`、
    ///   `totalContribution = 265.99999999999999999999999999`（差 **1e-26**）。
    ///   ⇒ 精确 `==` 落空 ⇒ 掉进下方 `Math.Round(…, 3)` 分支 ⇒ 逐 Task 漂移重新出现
    ///     ⇒ 越过 `ValidateHardResult` 第 3 项的 `+0.001m` 容差 ⇒ **合法全排定被判 Domain 失败**
    ///     （该次实跑正是因此整单 FAILED，`Task 520bbfca` ΣShare=44.335 vs Quantity=44.3333…）。
    ///
    /// **判据**：差值 ≤ `1e-9`（绝对量）即视为同值。
    ///   · 本域一切数量都以 **3 位小数**为粒度（份额落库 `DECIMAL(18,4)`），
    ///     真正不同的量必 ≥ 0.001 ⇒ 与 1e-9 相隔 6 个数量级，**不会被误判成相等**；
    ///   · 1e-26 级表示残渣比 1e-9 低 17 个数量级 ⇒ 一定被判为相等。
    ///
    /// **不影响任何不变量**：
    ///   · Allocation 级 `ΣShare == closureTarget` 由**末位补差**分支逐 Allocation 精确达成，与本判据无关；
    ///   · 本判据只决定「非末位 Task 要不要做 3 位量化」——判为相等时取 `c.ContributionQty` 原值，
    ///     比量化**更精确**，是沿用 2026-10-16 修复的同一口径，**不是放宽硬校验**。
    /// </summary>
    private static bool IsRatioOne(decimal closureTarget, decimal totalContribution)
    {
        if (totalContribution == closureTarget)
        {
            return true;
        }

        // 0.000000001m —— 见上方判据说明，不是业务容差，只是「十进制表示残渣」的识别带。
        return Math.Abs(closureTarget - totalContribution) <= 0.000000001m;
    }

    /// <summary>
    /// 计算「**末端 Task** × Demand」的产出构成行（N8-02，2026-10-17 从 <see cref="GenerateAllocationShares"/> 抽出）。
    ///
    /// **为什么要抽出来**：未排量 `U` 依赖 Demand 级已落定量，而份额的闭合目标（甲式）＝ `声明量 − 未排量`
    ///   ⇒ 二者互为输入。留在 `GenerateAllocationShares` 内会形成循环，故把「末端判定 + 构成拆解」
    ///   抽成独立方法，由 `Compress` 与 `GenerateAllocationShares` **各调用一次** ——
    ///   ⚠ 末端判定逻辑**只有一份**（不复制粘贴），两份调用结果必然一致。
    ///
    /// 返回行：`(TaskId, AllocationSequence, DemandKey, Qty)`。`DemandKey` 供调用方算 Demand 级已落定量；
    ///   ⚠ 这是**唯一**能拿到 Demand 级拆解的地方 —— `AllocationTaskShare`（`DomainSolveResult.cs:166-171`）
    ///   **不带 `DemandKey`**。
    /// </summary>
    /// <summary>
    /// 2026-11-20（本号位）**只在 `APS_DUMP_SHARE_LEDGER` 设了路径时**把三份内存事实原样落成 TSV：
    /// SHARE（`AllocationTaskShare`）、TERMINAL（末端构成）、TASK（资源/工序/起止）。
    /// 用途 = 0号位 v1.8 §二「47 条去向 + 关联资源占用差异」的逐键证据；**纯观测**，未设环境变量时零开销。
    /// 不写库、不进 `DomainSolveResult`、不改任何判定。
    /// </summary>
    private static void DumpShareAndTaskLedger(
        List<FinalTaskDraft> tasks,
        List<(string TaskId, long AllocationSequence, string DemandKey, decimal Qty)> terminalContributions,
        Dictionary<string, List<(string DemandKey, decimal ShareQty)>> allocationTaskShare)
    {
        // ── W1（0号位 任务包 §1.2）：**按「需求×Stage×Operation×执行批」的份额守恒账本** ──
        //   与下面的原始电子账并列导出（`APS_DUMP_BATCH_SHARE_LEDGER=<path>`，默认不写）。
        //   口径：同一需求的份额出现在该执行批的**每一道工序** Task 上（同额）⇒ 本账按
        //     (demandKey, batchKey, stage, op) 聚合，并在末列给出该需求的**批级合计/需求合计**，
        //   供审计直接判「同批各工序份额是否相等 / 各批合计是否等于该需求份额」。
        //   纯导出：不写份额表、不改判定、不参与硬校验。
        var batchLedgerPath = Environment.GetEnvironmentVariable("APS_DUMP_BATCH_SHARE_LEDGER");
        if (!string.IsNullOrWhiteSpace(batchLedgerPath))
        {
            try
            {
                var taskById = tasks
                    .GroupBy(t => t.FinalDraftId, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
                using var bw = new System.IO.StreamWriter(batchLedgerPath!, false, System.Text.Encoding.UTF8);
                bw.WriteLine("demandKey\tbatchKey\tstage\top\tqty\tbatchQty\topsConsistent\tdemandQty");

                // ⚠ **主源必须是 `terminalContributions`**，不是 `AllocationTaskShare`：
                //   后者只登记**合批/拆批的显式份额**（实测本域仅 1 个需求有行），普通单需求 Task 不写。
                //   `terminalContributions` 才是「该末端 Task 由哪些需求各占多少」的唯一运行期真相。
                //   展开到工序：同一执行批内各工序共享同一净量 ⇒ 先按批取工序集合，再按需求×批×工序出账。
                var opsByBatch = new Dictionary<string, List<(string Stage, string Op)>>(StringComparer.Ordinal);
                foreach (var t in tasks)
                {
                    var bk = t.ExecutionBatchDraftKey ?? "-";
                    if (!opsByBatch.TryGetValue(bk, out var list))
                    {
                        list = new List<(string, string)>();
                        opsByBatch[bk] = list;
                    }
                    var pair = (t.StageCode ?? string.Empty, t.OperationCode ?? string.Empty);
                    if (!list.Contains(pair)) list.Add(pair);
                }

                // ⚠ 三个坑（实测都踩过）：
                //   ①`terminalContributions` **在每道工序各登记同额**（17 道工序 × 150 ⇒ 求和得 2550）；
                //   ②同一 (需求,批) 可能有多个末端 Task ⇒ 也不能简单取首条；
                //   ③`AllocationTaskShare` 只覆盖合批/拆批的显式份额，普通单需求 Task 不写。
                //   ⇒ 正确口径：按 **(需求,批,工序)** 记账，同键多值必须相等（不等即真冲突，单独标出）；
                //     批份额取该批任一工序的值（各工序应同额）；需求份额 = 各批批份额之和。
                var perOpQty = new Dictionary<string, decimal>(StringComparer.Ordinal);
                var opConflict = new HashSet<string>(StringComparer.Ordinal);
                var conflictBatches = new HashSet<string>(StringComparer.Ordinal);
                // 2026-11-21 修（本号位自查）：**同一 (需求,批,工序) 可有多条末端构成** ——
                //   该工序被拆到多个 Task 上时（实测 `999597_36922` 的 J101 = 77+77+76），
                //   旧写法「首条为准」把这条工序记成 77，又用 77 去补其它工序（实际 230）
                //   ⇒ 批份额被低估成 1/3，两套账必然不闭合。
                //   正确：**末端构成在同一 (需求,批,工序) 内累加**。
                //   但 `AllocationTaskShare` 是**另一条口径**（合批/拆批的显式份额），与末端构成
                //   在合批场景会描述同一笔 ⇒ 它对同一键**只补缺、不累加**，避免算两遍。
                void RecordTerminal(string demandKey, string bk, string stage, string op, decimal qty)
                {
                    var key = $"{demandKey}\u0001{bk}\u0001{stage}\u0001{op}";
                    perOpQty.TryGetValue(key, out var existing);
                    perOpQty[key] = existing + qty;
                }

                void RecordShareIfAbsent(string demandKey, string bk, string stage, string op, decimal qty)
                {
                    var key = $"{demandKey}\u0001{bk}\u0001{stage}\u0001{op}";
                    if (!perOpQty.ContainsKey(key))
                    {
                        perOpQty[key] = qty;
                    }
                }

                foreach (var c in terminalContributions)
                {
                    if (!taskById.TryGetValue(c.TaskId, out var task)) continue;
                    RecordTerminal(c.DemandKey, task.ExecutionBatchDraftKey ?? "-",
                        task.StageCode ?? string.Empty, task.OperationCode ?? string.Empty, c.Qty);
                }
                foreach (var kv in allocationTaskShare)
                {
                    if (!taskById.TryGetValue(kv.Key, out var task)) continue;
                    foreach (var (demandKey, shareQty) in kv.Value)
                    {
                        RecordShareIfAbsent(demandKey, task.ExecutionBatchDraftKey ?? "-",
                            task.StageCode ?? string.Empty, task.OperationCode ?? string.Empty, shareQty);
                    }
                }

                // 补全：同一 (需求,批) 内有工序没有构成记录时，用该批其它工序的值补齐（各工序同额）。
                var rows = new List<(string Demand, string Batch, string Stage, string Op, decimal Qty)>();
                foreach (var g in perOpQty.GroupBy(kv => kv.Key.Split('\u0001')[0] + "\u0001" + kv.Key.Split('\u0001')[1],
                                                   StringComparer.Ordinal))
                {
                    var demandKey = g.Key.Split('\u0001')[0];
                    var bk = g.Key.Split('\u0001')[1];
                    var qty = g.Select(x => x.Value).First();
                    var recorded = g.Select(x =>
                    {
                        var parts = x.Key.Split('\u0001');
                        return (parts[2], parts[3]);
                    }).ToHashSet();
                    foreach (var (stage, op) in recorded)
                        rows.Add((demandKey, bk, stage, op, qty));
                    // 补齐该批的其它工序（无构成记录）
                    if (opsByBatch.TryGetValue(bk, out var ops))
                    {
                        foreach (var (stage, op) in ops)
                        {
                            if (!recorded.Contains((stage, op)))
                                rows.Add((demandKey, bk, stage, op, qty));
                        }
                    }
                    // 2026-11-21：`opConflict` 已停用 —— 拆工序场景下同一 (需求,批,工序) **应累加**，
                    //   不再视为冲突。各工序**汇总后**是否同额，由下面的 `batchConsistent` 列给出。
                    _ = opConflict;
                }

                // ⚠ 份额在**每道工序各记一条**（同额）⇒ 直接求和会把批份额放大 N 倍（实测 11 道工序 ×5 = 55）。
                //   ⇒ 批份额取「该批各工序的**单个值**」，一致性单独出列；需求份额 = 该需求**各批**的批份额之和。
                var batchQty = new Dictionary<string, decimal>(StringComparer.Ordinal);
                var batchConsistent = new Dictionary<string, bool>(StringComparer.Ordinal);
                foreach (var g in rows.GroupBy(r => r.Demand + "\u0001" + r.Batch, StringComparer.Ordinal))
                {
                    var distinct = g.Select(x => x.Qty).Distinct().ToList();
                    batchQty[g.Key] = distinct.Count > 0 ? distinct[0] : 0m;
                    batchConsistent[g.Key] = distinct.Count <= 1;
                }
                var demandQty = new Dictionary<string, decimal>(StringComparer.Ordinal);
                foreach (var g in rows.GroupBy(r => r.Demand, StringComparer.Ordinal))
                {
                    var sum = 0m;
                    foreach (var b in g.Select(x => x.Batch).Distinct(StringComparer.Ordinal))
                        sum += batchQty[g.Key + "\u0001" + b];
                    demandQty[g.Key] = sum;
                }

                foreach (var r in rows.OrderBy(x => x.Demand, StringComparer.Ordinal)
                                      .ThenBy(x => x.Batch, StringComparer.Ordinal)
                                      .ThenBy(x => x.Stage, StringComparer.Ordinal)
                                      .ThenBy(x => x.Op, StringComparer.Ordinal))
                {
                    var bk = r.Demand + "\u0001" + r.Batch;
                    bw.WriteLine(string.Join('\t',
                        r.Demand, r.Batch, r.Stage, r.Op,
                        r.Qty.ToString("G29"),
                        batchQty[bk].ToString("G29"),
                        batchConsistent[bk] ? "Y" : "N",
                        demandQty[r.Demand].ToString("G29")));
                }
            }
            catch
            {
                // 埋点失败绝不影响求解（与既有诊断出口同一纪律）。
            }
        }

        var path = Environment.GetEnvironmentVariable("APS_DUMP_SHARE_LEDGER");
        if (string.IsNullOrWhiteSpace(path)) return;

        try
        {
            using var writer = new System.IO.StreamWriter(path!, false, System.Text.Encoding.UTF8);
            writer.WriteLine("kind\ttaskId\tdemandKey\tallocSeq\tqty\tsourceDraft\tmaterial\tresource\tstage\top\tstart\tend\tbatchKey");

            foreach (var kv in allocationTaskShare)
            {
                foreach (var (demandKey, shareQty) in kv.Value)
                {
                    writer.WriteLine($"SHARE\t{kv.Key}\t{demandKey}\t\t{shareQty:G29}\t\t\t\t\t\t\t\t");
                }
            }

            foreach (var c in terminalContributions)
            {
                writer.WriteLine($"TERMINAL\t{c.TaskId}\t{c.DemandKey}\t{c.AllocationSequence}\t{c.Qty:G29}\t\t\t\t\t\t\t\t");
            }

            foreach (var t in tasks)
            {
                var start = t.PlannedStartTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                var end = t.PlannedEndTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                writer.WriteLine(
                    $"TASK\t{t.FinalDraftId}\t{t.SourceDraftId}\t\t{t.Quantity:G29}\t{t.SourceDraftId}"
                    + $"\t{t.MaterialId}\t{(t.ResourceId.HasValue ? t.ResourceId.Value.ToString(CultureInfo.InvariantCulture) : "null")}"
                    + $"\t{t.StageCode ?? ""}\t{t.OperationCode ?? ""}\t{start}\t{end}\t{t.ExecutionBatchDraftKey ?? ""}");
            }
        }
        catch
        {
            // 埋点失败绝不影响求解（与既有诊断出口同一纪律）。
        }
    }

    private List<(string TaskId, long AllocationSequence, string DemandKey, decimal Qty)> BuildTerminalContributions(
        List<FinalTaskDraft> tasks,
        DomainSolveRequest request,
        ConstraintContext constraints,
        Dictionary<string, List<(string DemandKey, decimal ShareQty)>> mergeLineage)
    {
        // P0-04/P0-05修复：按 LogicalDemandKey 建索引，供 merge 血缘展开
        var demandByKey = request.LogicalProductionDemands
            .ToDictionary(d => d.LogicalDemandKey);

        // 构建TaskDependency，用于识别末端Task
        var downstreamTasks = new HashSet<string>();
        foreach (var demandGroup in tasks.GroupBy(t => t.SourceDraftId))
        {
            if (!demandByKey.TryGetValue(demandGroup.Key, out var demand))
                continue;

            // P0-04（反证 ⑧）：末端判定同源**逐批** —— 多批时按批键分区 + 按**批键**取图，
            //   否则需求级图（多批时 `ChosenRoutePaths` 未登记，会回落需求声明路径）可能与本批实际路径不符
            //   ⇒ 末端集合算错 ⇒ AllocationTaskShare 归错 Task。
            foreach (var batchTasks in PartitionByExecutionBatch(demandGroup))
            {
                var batchKeyForLookup = FirstBatchKey(batchTasks);
                if (!TryGetGraphForBatch(constraints, batchKeyForLookup, demand, out var routingGraph)
                    || routingGraph.Dependencies.Count == 0)
                {
                    // 2026-11-21（本号位自查）：需求上 `RouteCode/PathId` 为 **null** 时（RT-003 多路径待选，
                    //   实测 `999597_36704/FREE`：RouteCode=null / PathId=null），按需求取到的图**没有依赖边**，
                    //   于是本批全部 Task 被当末端 ⇒ 构成合计 ≫ 声明量 ⇒ `声明量 − 已落定` 夹 0 ⇒ 未排量消失。
                    //   **修法不是猜**：`FinalTaskDraft.RouteCode/PathId` 按冻结必须回传**真实选定**的 Route/Path，
                    //   用 Task 上的这对值向同一批键**重取一次图**；取不到就保持原状（不臆造顺序）。
                    //   ⚠ `OperationSeq` 恒为 0（契约明文「DAG 已废弃线性顺序号」）⇒ 绝不用它排序。
                    var pathCarrier = batchTasks.FirstOrDefault(t =>
                        !string.IsNullOrEmpty(t.RouteCode) || t.PathId.HasValue);
                    // `FinalTaskDraft.PathId` 是 `long?`，而图查找键是 `int?` ⇒ 只在可容纳时转换
                    int? pathIdForLookup = pathCarrier?.PathId is long pid && pid <= int.MaxValue && pid >= int.MinValue
                        ? (int)pid
                        : null;
                    if (pathCarrier is not null && !string.IsNullOrEmpty(batchKeyForLookup)
                        && constraints.TryGetBatchRoutingGraph(
                               batchKeyForLookup, demand.MaterialId, pathCarrier.RouteCode, pathIdForLookup,
                               out var graphFromTasks)
                        && graphFromTasks.Dependencies.Count > 0)
                    {
                        routingGraph = graphFromTasks;
                    }
                    else
                    {
                        // 仍取不到 ⇒ 不判末端归属（保持旧行为：全部按末端），把差异留给两套账去暴露。
                        continue;
                    }
                }

                // 标记所有有downstream的Task（非末端）。
                // 0号位 2026-09-29 裁决 §5.3：节点身份 = (StageCode, OperationCode)。
                // 同一物料的不同 Stage 可能出现**相同 OperationCode**（2号位 实测 117 物料）。
                // 边端点升维后 dep.From.StageCode 直接可用 ⇒ **取消**原先「Stage 不可得则退回单键匹配」
                // 的兜底：那个兜底正是单键任取（会把别的 Stage 的同名 Task 误标为非末端 ⇒ AllocationTaskShare 归错 Task）。
                var markedInBatch = 0;
                foreach (var depList in routingGraph.Dependencies.Values)
                {
                    foreach (var dep in depList)
                    {
                        // 2026-11-21 修（本号位自查）：同一道工序**被拆成多个 Task** 时
                        //   （实测 `999597_36922` 的 J101 = 77+77+76），旧写法 `FirstOrDefault`
                        //   只把**第一个**标成"有下游"，其余两个被误判为末端 ——
                        //   后果：被标中的那道**永远不计入任何末端构成**（该需求的 77 件凭空消失），
                        //         另两道反而被算进份额 ⇒ 需求份额 153 ≠ 实排 230。
                        //   ⇒ 必须把**所有**匹配该 (Stage, Operation) 的 Task 都标成非末端。
                        foreach (var upstreamTask in batchTasks)
                        {
                            if (upstreamTask.OperationCode == dep.From.OperationCode &&
                                string.Equals(upstreamTask.StageCode, dep.From.StageCode, StringComparison.Ordinal))
                            {
                                if (downstreamTasks.Add(upstreamTask.FinalDraftId))
                                {
                                    markedInBatch++;
                                }
                            }
                        }
                    }
                }

                // 2026-11-21（本号位自查，**只留注释，不产 Trace**）：
                //   `markedInBatch == 0` 表示**本批图仍没有一条可用的边**（上面按 Task 真实 Route/Path 重取后依然如此）。
                //   此时的批量后果：本批全部 Task 按末端计构成 ⇒ 构成合计 ≫ 声明量
                //   ⇒ `声明量 − 已落定` 夹到 0 ⇒ 未排量消失。**本处不再猜测**：
                //     · `OperationSeq` 恒为 0（契约明文「DAG 路由已废弃线性顺序号」）；
                //     · 按 `OperationCode` 字典序排是命名假设，不是排程事实。
                //   ⇒ 交给两套账暴露，由回执报 0号位/2号位。
                _ = markedInBatch;
            }
        }

        // 展开每个末端 Task 的真实 (Demand, Qty) 构成（含 merge 血缘）
        var result = new List<(string TaskId, long AllocationSequence, string DemandKey, decimal Qty)>();
        var execQtyByBatchOp = BuildExecQtyByBatchOp(tasks, constraints);
        foreach (var t in tasks)
        {
            if (downstreamTasks.Contains(t.FinalDraftId))
                continue;

            foreach (var c in GetTaskDemandComposition(t, demandByKey, mergeLineage, constraints.RawBatchNetByExecutionBatchKey, execQtyByBatchOp, constraints))
            {
                result.Add((t.FinalDraftId, c.Demand.AllocationSequence, c.Demand.LogicalDemandKey, c.Qty));
            }
        }

        return result;
    }

    /// <summary>
    /// 仅供 `LPS.APS.Tests`（`InternalsVisibleTo`）使用：直接暴露私有
    /// <see cref="GenerateAllocationShares"/>，用于「**逐 Task 份额闭合**」的**鉴别性**反证
    /// （2026-10-16 容差漂移修复）。生产路径仍只经 <see cref="Compress"/>。
    /// </summary>
    internal List<AllocationTaskShare> GenerateAllocationSharesForTest(
        List<FinalTaskDraft> tasks,
        DomainSolveRequest request,
        ConstraintContext constraints,
        Dictionary<string, List<(string DemandKey, decimal ShareQty)>> mergeLineage,
        Dictionary<long, decimal>? unscheduledQtyByAllocation = null)
        => GenerateAllocationShares(
            tasks,
            BuildTerminalContributions(tasks, request, constraints, mergeLineage),
            request,
            unscheduledQtyByAllocation ?? new Dictionary<long, decimal>());

    /// <summary>
    /// **执行批 × 工序 → 该批该工序的执行量合计**（0号位 v1.7，2026-11-19）。
    /// 用途：Phase4 把同一批同一工序再拆成多个 Task 时，按占比把该批 `Q_raw` 分摊到各片
    ///   —— 保证「逐工序 Σ构成 = Q_raw」，同时执行量仍是整数（`Σ 执行量 = Q_exec`）。
    /// 虚拟节点不计（非生产载体）。
    /// </summary>
    private static Dictionary<(string BatchKey, string OperationCode), decimal> BuildExecQtyByBatchOp(
        List<FinalTaskDraft> tasks,
        ConstraintContext? constraints = null)
    {
        var map = new Dictionary<(string, string), decimal>();
        foreach (var t in tasks)
        {
            if (t.IsVirtual) continue;
            if (t.ExecutionBatchDraftKey is not { } batchKey) continue;
            // 锁定锚点是**冻结事实**（既有执行身份），其数量不属于本批新增的 Q_raw ⇒ 不参与分摊分母。
            if (constraints is not null
                && constraints.LockedTasks.ContainsKey(
                    (t.SourceDraftId, t.StageCode ?? string.Empty, t.OperationCode ?? string.Empty)))
            {
                continue;
            }
            var key = (batchKey, t.OperationCode ?? string.Empty);
            map[key] = map.GetValueOrDefault(key) + t.Quantity;
        }
        return map;
    }

    /// <summary>
    /// P0-05修复：展开一个末端Task承载的真实 (Demand, Qty) 构成。
    /// 合并任务（M:N）会承载多个 Demand：merge 血缘里记录的份额 + SourceDraftId 锚点 Demand 的剩余份额。
    /// </summary>
    private List<(LogicalProductionDemand Demand, decimal Qty)> GetTaskDemandComposition(
        FinalTaskDraft task,
        Dictionary<string, LogicalProductionDemand> demandByKey,
        Dictionary<string, List<(string DemandKey, decimal ShareQty)>> mergeLineage,
        IReadOnlyDictionary<string, decimal>? rawBatchNetByBatchKey = null,
        IReadOnlyDictionary<(string BatchKey, string OperationCode), decimal>? execQtyByBatchOp = null,
        ConstraintContext? constraints = null)
    {
        var composition = new List<(LogicalProductionDemand, decimal)>();
        decimal mergedTotal = 0m;

        // ── 0号位 v1.7（2026-11-19）：**同一批同一工序被 Phase4 再拆时，血缘份额同样按执行量占比分摊** ──
        //   只缩放锚点、不缩放血缘 ⇒ 每片都带**整份**血缘 ⇒ 逐工序 Σ 会按片数放大（合批 × 再拆的交集）。
        //   占比分母 = 本批本工序执行量合计；单 Task 未拆 ⇒ 占比 1（零变化）。
        decimal splitRatio = 1m;
        var hasRawBatch = rawBatchNetByBatchKey is not null
            && task.ExecutionBatchDraftKey is { } rawBatchKey
            && rawBatchNetByBatchKey.TryGetValue(rawBatchKey, out var rawBatchQty)
            && rawBatchQty > 0m;
        if (hasRawBatch
            && execQtyByBatchOp is not null
            && execQtyByBatchOp.TryGetValue(
                (task.ExecutionBatchDraftKey!, task.OperationCode ?? string.Empty), out var totalExecForTask)
            && totalExecForTask > 0m
            && totalExecForTask != task.Quantity)
        {
            splitRatio = task.Quantity / totalExecForTask;
        }

        // 合并进来的 Demand（merge 血缘）
        if (mergeLineage.TryGetValue(task.FinalDraftId, out var merged))
        {
            foreach (var (demandKey, shareQty) in merged)
            {
                if (demandByKey.TryGetValue(demandKey, out var mergedDemand))
                {
                    var scaledShare = splitRatio == 1m ? shareQty : shareQty * splitRatio;
                    composition.Add((mergedDemand, scaledShare));
                    mergedTotal += scaledShare;
                }
            }
        }

        // ── 锚点 Demand（SourceDraftId）承担剩余份额 ──
        //   0号位 v1.7（2026-11-19）两类小数：第二类的 `task.Quantity` 是**圆整后的执行量**（如 15），
        //   原始需求净量是 14.754 ⇒ 直接用 `Quantity − Σ血缘` 会把 0.246 的圆整增量算成该需求的份额
        //   （需求份额被夸大、`ΣShare` 也会超过 `ΣNetOutputQty`）。故锚点基数优先取
        //   **本执行批的原始净量**（`RawBatchNetByExecutionBatchKey`，Phase2 批形成时登记、永不被圆整改写）：
        //     · 独批未合批：锚点 = Q_raw（14.754），圆整增量不归属任何需求 ✓
        //     · 合批：血缘已含锚点自身（`TryMergeDemandIntoTask` 显式登记）⇒ 锚点 = Q_raw目标 − Σ血缘 ≤ 0 ⇒ 不重复计 ✓
        //     · 未登记（A/B、整数需求、测试夹具）⇒ 回落 `Quantity`，与补丁前逐字相同（零回归）。
        if (demandByKey.TryGetValue(task.SourceDraftId, out var anchorDemand))
        {
            // 锚点量口径（0号位 v1.7，2026-11-19）：
            //   · **有原始净量登记**（本任务执行批在 Phase2 批形成时有 Q_raw）⇒ 锚点量 = 本批 Q_raw 本身。
            //     血缘只记**被并入成员**，锚点一直是隐式来源 ⇒ 不再用 `Quantity − Σ血缘`：
            //     第二类的 Quantity 已是 `ceil(Q_raw_group)`，相减会把圆整增量算成锚点需求的份额。
            //     例 N-03：Quantity=20、血缘=[B:4.7666]、Q_raw(锚批)=14.754 ⇒ 锚点 14.754（合计 19.5206，✓ 不是 20）；
            //     合批后再合批：Q_raw(锚批) 不变 + 血缘累加其他成员 ⇒ 仍精确等于组原始合计。
            //   · **无登记**（A/B、测试夹具、无批键 Task）⇒ 逐字回落旧式 `Quantity − Σ血缘`（零回归）。
            decimal anchorQty;
            // 锁定锚点 = 冻结事实：数量原样计入构成，**不**参与本批 Q_raw 分摊（其量不在本批 Q_raw 里）。
            var isLockedAnchor = constraints is not null
                && constraints.LockedTasks.ContainsKey(
                    (task.SourceDraftId, task.StageCode ?? string.Empty, task.OperationCode ?? string.Empty));
            if (isLockedAnchor)
            {
                anchorQty = task.Quantity - mergedTotal;
            }
            else if (rawBatchNetByBatchKey is not null
                && task.ExecutionBatchDraftKey is { } anchorBatchKey
                && rawBatchNetByBatchKey.TryGetValue(anchorBatchKey, out var rawBatchNet)
                && rawBatchNet > 0m)
            {
                // ── 0号位 v1.7（2026-11-19）修正：**按本批本工序的执行量占比**分摊 Q_raw ──
                //   背景（FAMILY_CYL 离线重放实测）：同一执行批被 Phase4 再拆成多个 Task 时，
                //   若逐 Task 取 `min(Q_raw, Quantity)`，未拆工序得 Q_raw、拆分工序得「各片之和 = Q_exec」
                //   ⇒ 同一批内两道工序的构成不一致（2400.12 vs 2401）⇒ L3 `BATCH_OP_QTY_MISMATCH` 硬拒。
                //   正确口径：本批本工序的构成合计必须恒等于 Q_raw（需求账），
                //   按 `Q_raw × 本 Task 执行量 ÷ 本批本工序执行量合计` 分摊 ⇒ 逐工序 Σ = Q_raw，
                //   且与执行量成正比（不改变任何需求份额总量，只消除「谁承担圆整残差」的歧义）。
                //   单 Task 未拆：占比 = 1 ⇒ 恰为 Q_raw（N-02 的 14.754 不受影响）。
                if (execQtyByBatchOp is not null
                    && execQtyByBatchOp.TryGetValue((anchorBatchKey, task.OperationCode ?? string.Empty), out var totalExecQty)
                    && totalExecQty > 0m)
                {
                    anchorQty = rawBatchNet * task.Quantity / totalExecQty;
                }
                else
                {
                    anchorQty = Math.Min(rawBatchNet, task.Quantity);
                }
            }
            else
            {
                anchorQty = task.Quantity - mergedTotal;
            }

            if (anchorQty > 0)
            {
                composition.Add((anchorDemand, anchorQty));
            }
        }

        return composition;
    }

    /// <summary>
    /// 生成 TaskDependency（基于 Routing 工序依赖关系）
    /// 文档：§五 5.3
    /// P0-13修复：根据工艺路线生成工序间的物理依赖关系
    /// </summary>
    private List<FinalTaskPeggingDraft> GenerateTaskDependencies(
        List<FinalTaskDraft> tasks,
        DomainSolveRequest request,
        ConstraintContext constraints)
    {
        var dependencies = new List<FinalTaskPeggingDraft>();

        // 按 SourceDraftId（需求）分组任务
        var tasksByDemand = tasks
            .GroupBy(t => t.SourceDraftId)
            .ToDictionary(g => g.Key, g => g.OrderBy(t => t.PlannedStartTime).ToList());

        // ── 2026-11-10 B-02 第一刀：**需求查表从 O(n) 线性扫改成 O(1) 字典** ──
        //   原实现：下面那个 179,528 次的外层循环里，每个需求都做一次
        //     `request.LogicalProductionDemands.FirstOrDefault(d => d.LogicalDemandKey == key)`
        //   —— 对**全量需求列表**的线性扫描 + 字符串比较，且发生在循环内部
        //   ⇒ 复杂度 O(需求数²)，全量约 1.6×10¹⁰ 次比较。
        //   实测（50k 档）：`GenerateDependencies` = 14,076 ms，是 Phase5 单项最大的一块。
        //   改法：循环外建一次字典（O(n)），循环内 O(1) 查。
        //   【等价性】`FirstOrDefault` 取**首个**匹配；这里 `GroupBy + First` 同样取首个，
        //     且天然容忍重复键（直接用 `ToDictionary` 遇重复键会抛，反而更脆）。
        var demandByKey = request.LogicalProductionDemands
            .GroupBy(d => d.LogicalDemandKey, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        // 为每个需求生成工序依赖
        foreach (var demandGroup in tasksByDemand)
        {
            // B-02：改用循环外建好的字典（原为线性 `FirstOrDefault`，O(需求数²)）
            if (!demandByKey.TryGetValue(demandGroup.Key, out var demand)) continue;

            // ── P0-04（0号位 2026-10-07《未命名的Markdown文件 (7).md》§六 / §十三 反证 ⑧）：**逐批**建边 ──
            //   旧实现按需求整体取 `demandGroup.Value` ⇒ 同一需求的两批 Task 落在同一集合，
            //   数量不等时走下方「均摊」分支 ⇒ 给**全部上游 × 全部下游**建边 ⇒ **批间交叉**
            //   （Batch-001 的 OP10 连到 Batch-002 的 OP20）。分区后每批只在本批 Task 内配对，永不跨批。
            foreach (var batchTasks in PartitionByExecutionBatch(demandGroup.Value))
            {
                // 取图（RT-002：复用 Phase2 选中路径，不重选、不串 Path）：
                // 多批 ⇒ 按**批键**取本批选中路径（不串批）；无批键 ⇒ 回落需求级取图。
                if (!TryGetGraphForBatch(constraints, FirstBatchKey(batchTasks), demand, out var routingGraph))
                    continue;

                // 遍历工艺路线中的依赖关系
                // 第5轮修复：Split场景下，一个Operation可能对应多个Task，必须为所有组合建立Dependency
                foreach (var depList in routingGraph.Dependencies.Values)
                {
                    foreach (var dep in depList)
                    {
                        // 找到对应的所有上游Task和下游Task
                        // 0号位 2026-09-29 裁决 §5.3：节点身份 = (StageCode, OperationCode)，
                        // 同码跨 Stage 时单键会把另一 Stage 的同名 Task 也算进来（血缘错接）。
                        var upstreamTasks = batchTasks
                            .Where(t => t.OperationCode == dep.From.OperationCode &&
                                        string.Equals(t.StageCode, dep.From.StageCode, StringComparison.Ordinal))
                            .ToList();
                        var downstreamTasks = batchTasks
                            .Where(t => t.OperationCode == dep.To.OperationCode &&
                                        string.Equals(t.StageCode, dep.To.StageCode, StringComparison.Ordinal))
                            .ToList();

                        // P0-06修复：Split场景不再做全量交叉积（那会把整条需求数量重复算到每条边）。
                        // 等数量时按下标一一配对（每条边取下游Task真实数量）；
                        // 数量不等时，把每个下游Task的数量按上游个数均摊，避免数量重复累计。
                        if (upstreamTasks.Count == 0 || downstreamTasks.Count == 0)
                        {
                            continue;
                        }

                        if (upstreamTasks.Count == downstreamTasks.Count)
                        {
                            for (int i = 0; i < upstreamTasks.Count; i++)
                            {
                                dependencies.Add(new FinalTaskPeggingDraft
                                {
                                    UpstreamFinalDraftId = upstreamTasks[i].FinalDraftId,
                                    DownstreamFinalDraftId = downstreamTasks[i].FinalDraftId,
                                    UpstreamMaterialId = demand.MaterialId,
                                    DownstreamMaterialId = demand.MaterialId,
                                    Quantity = downstreamTasks[i].Quantity,
                                    UOM = string.Empty,
                                    InheritedPriority = demand.DemandSequence,
                                    DependencyType = dep.DependencyType,
                                    LagTime = dep.LagTime
                                });
                            }
                        }
                        else
                        {
                            foreach (var downstreamTask in downstreamTasks)
                            {
                                decimal edgeQty = Math.Round(downstreamTask.Quantity / upstreamTasks.Count, 3);
                                foreach (var upstreamTask in upstreamTasks)
                                {
                                    dependencies.Add(new FinalTaskPeggingDraft
                                    {
                                        UpstreamFinalDraftId = upstreamTask.FinalDraftId,
                                        DownstreamFinalDraftId = downstreamTask.FinalDraftId,
                                        UpstreamMaterialId = demand.MaterialId,
                                        DownstreamMaterialId = demand.MaterialId,
                                        Quantity = edgeQty,
                                        UOM = string.Empty,
                                        InheritedPriority = demand.DemandSequence,
                                        DependencyType = dep.DependencyType,
                                        LagTime = dep.LagTime
                                    });
                                }
                            }
                        }
                    }
                }
            }
        }

        // 跨物料 Task-to-Task 血缘（0号位 2026-09-10 裁决 §十七 明文：TaskDependency 必须由 1号位 生成）。
        // 上方循环只产「同物料工序间」边（输入 RoutingDependencies）；本行补「跨物料父-子」边。
        dependencies.AddRange(GenerateCrossMaterialDependencies(tasks, request, constraints));

        return dependencies;
    }

    /// <summary>
    /// P0-04（0号位 2026-10-07《未命名的Markdown文件 (7).md》§六 / §十三 反证 ⑧）：把一个需求名下的 Task
    /// 按**执行批**分区 —— 批内自成一条完整链，**批间不得交叉**（TaskDependency / 末端判定同源）。
    ///
    /// 分区规则（保守、零回归）：
    ///   · 该需求名下**至多一个**非空 `ExecutionBatchDraftKey` ⇒ **不分区**（单批 / 全无批键 ⇒ 与旧行为逐字一致）。
    ///     锚点继承任务在路径身份不可解时 `ExecutionBatchDraftKey = null`（`PhaseTwoInitialScheduler.cs:226`），
    ///     与同需求的单批新任务同组 ⇒ **不丢边**。
    ///   · 出现 **≥2 个**不同非空批键 ⇒ 按批键分区；`null` 批键单独成区 —— **不猜批身份**
    ///     （0号位 §六 明令不得用 `LogicalDemandKey` 反推批身份；无批键的 Task 本就不构成「一条完整 Path 的执行批」）。
    ///
    /// 分区内**保持原顺序**（`GroupBy` 保序）⇒ 下游「等数量按下标一一配对」仍按时间序配对，行为不变。
    /// </summary>
    private static List<List<FinalTaskDraft>> PartitionByExecutionBatch(IEnumerable<FinalTaskDraft> demandTasks)
    {
        var all = demandTasks.ToList();

        var distinctKeys = all
            .Select(t => t.ExecutionBatchDraftKey)
            .Where(k => !string.IsNullOrEmpty(k))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (distinctKeys.Count <= 1)
        {
            return new List<List<FinalTaskDraft>> { all };
        }

        return all
            .GroupBy(t => t.ExecutionBatchDraftKey ?? string.Empty, StringComparer.Ordinal)
            .Select(g => g.ToList())
            .ToList();
    }

    /// <summary>取该分区内的执行批键（分区内最多一个非空键；全空 ⇒ null）。</summary>
    private static string? FirstBatchKey(IEnumerable<FinalTaskDraft> batchTasks)
        => batchTasks.Select(t => t.ExecutionBatchDraftKey)
            .FirstOrDefault(k => !string.IsNullOrEmpty(k));

    /// <summary>
    /// 取本**批**的 Routing 图（RT-002：复用 Phase2 选中路径，不重选、不串 Path）：
    ///   有批键 ⇒ <see cref="ConstraintContext.TryGetBatchRoutingGraph"/>（批键未登记时其内部同样回落
    ///   「需求固定路径 → 唯一那条」，与需求级取图**逐字同源**，故锚点继承批零回归）；
    ///   无批键 ⇒ 需求级 <see cref="ConstraintContext.TryGetDemandRoutingGraph"/>。
    /// </summary>
    private static bool TryGetGraphForBatch(
        ConstraintContext constraints,
        string? batchKey,
        LogicalProductionDemand demand,
        [NotNullWhen(true)] out RoutingGraph? routingGraph)
    {
        if (!string.IsNullOrEmpty(batchKey))
        {
            return constraints.TryGetBatchRoutingGraph(
                batchKey, demand.MaterialId, demand.RouteCode, demand.PathId, out routingGraph);
        }

        return constraints.TryGetDemandRoutingGraph(
            demand.LogicalDemandKey, demand.MaterialId, demand.RouteCode, demand.PathId, out routingGraph);
    }

    /// <summary>
    /// 跨物料 Task-to-Task 血缘边（父件 ← 子件），消费 request.MaterialRequirementLinks。
    ///
    /// 口径依据（0号位《多层BOM任务喂任务血缘闭环正式裁决 v1.0 20260910》）：
    ///   • 归属（§十七 + §二十三-3）：必须由 1号位 生成，2号位 不得提前产 TaskId→TaskId。
    ///   • 端点（§十五 / §二十二）：上游 = 子件「达到供给阈值」完成的 Task。
    ///     V1 `ChildRequiredStageCode` 尚未上 1↔2 契约 → 按 §二十二 明文默认**保守**取
    ///     「子件完整 Routing 完成」= 子件该需求下最晚完成的 Task
    ///     （与 Phase2 demandCompletion 同口径，见 PhaseTwoInitialScheduler.cs:914）。
    ///     下游 = 父件该需求下最早开始的 Task（V1 保守：首道即需料）。
    ///     ⚠ 父件多工序时的「消费工序」口径待 2号位 明确（1号位 20260924 回执 §七）。
    ///   • 数量（§十六 / §十九-2.4）= **生产 Task 实际提供份额** = 子件生产需求 NetOutputQty；
    ///     **非** `RequiredQty`（= 父层对子件的完整需求量，如 A→B=200），否则会把库存/PI 承接
    ///     的份额误记为生产血缘（§二十三-9 禁止）。
    ///   • 判别（R4）：跨物料靠 `UpstreamMaterialId != DownstreamMaterialId`，不新增枚举。
    ///   • 子件或父件未排成 → 无血缘可产（父件本就 Unscheduled），跳过。
    /// </summary>
    private static List<FinalTaskPeggingDraft> GenerateCrossMaterialDependencies(
        List<FinalTaskDraft> tasks,
        DomainSolveRequest request,
        ConstraintContext constraints)
    {
        var dependencies = new List<FinalTaskPeggingDraft>();

        var links = request.MaterialRequirementLinks;
        if (links == null || links.Count == 0)
        {
            return dependencies;
        }

        var tasksByDemand = tasks
            .GroupBy(t => t.SourceDraftId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var demandByKey = request.LogicalProductionDemands
            .GroupBy(d => d.LogicalDemandKey)
            .ToDictionary(g => g.Key, g => g.First());

        // 同一条 (上游Task, 下游Task) 不重复产出（BOM 可能有多条同边）
        var emitted = new HashSet<(string Up, string Down)>();

        foreach (var link in links)
        {
            // 0910 §二十 Case B：子件全库存 / 采购占位 → ProducerLogicalDemandKey = null
            //（2号位 20260924 落码方案 (a)：link 仍产，以保留「父需求→子需求」真相）。
            // 此时无子件生产身份 → 无供给 Task → 按 §二十「不生成 B 生产 Task → A TaskDependency」跳过。
            // ⚠ 必须先判 null 再查字典：Dictionary.TryGetValue(null) 抛 ArgumentNullException
            //   （注意 HashSet<T>.Contains(null) 只是返回 false，两者语义不同，勿混用）。
            var producerKey = link.ProducerLogicalDemandKey;
            if (producerKey is null)
            {
                continue;
            }

            if (!tasksByDemand.TryGetValue(producerKey, out var producerTasks)
                || producerTasks.Count == 0)
            {
                continue;   // 子件未排成：无供给 Task
            }

            if (!tasksByDemand.TryGetValue(link.ConsumerLogicalDemandKey, out var consumerTasks)
                || consumerTasks.Count == 0)
            {
                continue;   // 父件未排成：无消费 Task
            }

            var upstreamTask = producerTasks.OrderByDescending(t => t.PlannedEndTime).First();
            var downstreamTask = consumerTasks.OrderBy(t => t.PlannedStartTime).First();

            // R4 判别式：同物料边由上方 RoutingDependency 循环承载，此处不得重复产出。
            if (upstreamTask.MaterialId == downstreamTask.MaterialId)
            {
                continue;
            }

            if (!emitted.Add((upstreamTask.FinalDraftId, downstreamTask.FinalDraftId)))
            {
                continue;
            }

            // §十六：数量只记由生产 Task 实际提供的新增生产份额。
            // 生产需求缺失（异常数据）时退化为完整需求量，仅作防御。
            var quantity = demandByKey.TryGetValue(producerKey, out var producerDemand)
                ? producerDemand.NetOutputQty
                : link.RequiredQty;

            // P1-12 跨厂滞后（分钟）。
            // ⚠ 2026-11-13 更正：原注写「当前 2号位 血缘边恒同厂 → 恒 0（1号位 20260924 回执 §六 已对齐）」，
            //   CF-007 落地后**不再成立** —— 跨厂 SH 的 LagMinutes 会非 0（跨厂 LT；
            //   0号位 2026-11-13 已裁「合法多层兜底解析后提供，缺失不得按 0」）。
            //   本方法读的是实际值，**逻辑无需改动**；原「恒 0」只描述当时的输入，不是本方法的假设。
            decimal lagMinutes = 0m;
            if (constraints.CrossMaterialLagMinutes.TryGetValue(
                    (link.ConsumerLogicalDemandKey, producerKey), out var lag))
            {
                lagMinutes = lag;
            }

            var inheritedPriority = demandByKey.TryGetValue(link.ConsumerLogicalDemandKey, out var consumerDemand)
                ? consumerDemand.DemandSequence
                : 0;

            dependencies.Add(new FinalTaskPeggingDraft
            {
                UpstreamFinalDraftId   = upstreamTask.FinalDraftId,
                DownstreamFinalDraftId = downstreamTask.FinalDraftId,
                UpstreamMaterialId     = upstreamTask.MaterialId,
                DownstreamMaterialId   = downstreamTask.MaterialId,
                Quantity               = quantity,
                UOM                    = string.Empty,   // 与同物料工序边同口径；如需子件 UOM 请 2号位 指明
                InheritedPriority      = inheritedPriority,
                DependencyType         = "ES",           // 0911 口径基线表：V1 只用 ES
                LagTime                = lagMinutes
            });
        }

        return dependencies;
    }

    /// <summary>
    /// **TaskDependency 硬约束判据**（`ValidateHardResult` 第 7 项的唯一实现）。返回 null 表示通过。
    ///
    /// 2026-10-28 从 `ValidateHardResult` 就地抽出：判据/顺序/文本**一字未改**，
    /// 目的是让「Phase5 快照重放」测试能用**同一份**判据检查压实后的任务表
    /// （快照重放见 `LPS.APS.Tests/Unit/PhaseFiveReplayTests.cs`）。
    /// 抽出的原因很实际：`ValidateHardResult` 需要份额、合批血缘、未排清单等 8 项入参，
    /// 而依赖越序这条**只依赖任务表 + 依赖表**，重放侧刚好只有这两样。
    /// </summary>
    private static ValidationResult? CheckTaskDependencies(
        List<FinalTaskDraft> tasks,
        List<FinalTaskPeggingDraft> taskDependencies,
        IReadOnlyDictionary<(string Parent, string Child), DateTime>? ledgerReady = null,
        // 2026-12-08：P2 当次实际使用的跨物料下界（`ConstraintContext.DemandMaterialFloor`）。
        //   与 `need`（P5 台账齐套时点）并排输进失败串，用来一眼判「P2 floor 没生效」还是「P2/P5 口径不一致」。
        IReadOnlyDictionary<string, DateTime>? demandFloor = null,
        // 2026-12-08：失败时把该边的**台账明细整段**打出来（供给事件 / 各家份额 / required）。
        //   非空才输出；为 null 时行为与改前逐字一致（Phase5 快照重放与既有单测都走 null）。
        ConstraintContext? constraints = null,
        DomainSolveRequest? request = null,
        // 2026-12-09：失败报文里的 `required` 必须与判定同源（已落份额推导），
        //   否则报文说 50、判定按 20 比，排查会被引向错误方向。非空才重算；null 时报文退回边口径。
        IReadOnlyDictionary<string, decimal>? landedOriginalShareByDemand = null,
        // 2026-12-16（0号位 v1.9 H2「DEPORD 与独立合法件」）：带出违例**下游需求键**，
        //   供调用方做局部隔离；为 null 时行为与改前逐字一致。
        ICollection<string>? violatingDownstreamSink = null)
    {
        var taskDict = tasks.ToDictionary(t => t.FinalDraftId);
        foreach (var dep in taskDependencies)
        {
            // 检查上游Task是否存在
            if (!taskDict.TryGetValue(dep.UpstreamFinalDraftId, out var upstreamTask))
            {
                return new ValidationResult
                {
                    IsValid = false,
                    ErrorMessage = $"UPMISS|up={dep.UpstreamFinalDraftId}|down={dep.DownstreamFinalDraftId} TaskDependency引用的上游Task {dep.UpstreamFinalDraftId} 不存在"
                };
            }

            // 检查下游Task是否存在
            if (!taskDict.TryGetValue(dep.DownstreamFinalDraftId, out var downstreamTask))
            {
                return new ValidationResult
                {
                    IsValid = false,
                    ErrorMessage = $"DOWNMISS|up={dep.UpstreamFinalDraftId}|down={dep.DownstreamFinalDraftId} TaskDependency引用的下游Task {dep.DownstreamFinalDraftId} 不存在"
                };
            }

            // 检查时间约束：下游开始时间必须 >= 上游结束时间 + Lag。
            //   0号位 v2.16 §3：跨物料边若台账给出「必要量阈值达成时点 + 适用 LT」，
            //   以台账为准（可早于上游全量完工）；台账不可用 ⇒ 仍按上游 Task 完工 + lag（保守）。
            var lagTime = TimeSpan.FromMinutes((double)dep.LagTime);
            var earliestDownstreamStart = upstreamTask.PlannedEndTime + lagTime;
            // 判定基准必须随报文一起输出（2026-12-08 修）：
            //   台账有值时**实际比较对象是 `ledgerNeed`**，而旧报文只打印 `upEnd`
            //   ⇒ 出现「下游 2026-12-09 早于上游 2026-11-24」这种字面自相矛盾的失败串，
            //   把排查引向错误方向（PV999726 实测中招）。
            var needBasis = "UPEND";
            // 两侧身份提前取出：失败诊断也要用（原先是 if 内的模式变量，作用域出不了 if）。
            var parentKey = downstreamTask.SourceDraftId;
            var childKey = upstreamTask.SourceDraftId;
            if (ledgerReady is not null
                && parentKey is { } parentForKey
                && childKey is { } childForKey
                && ledgerReady.TryGetValue((parentForKey, childForKey), out var ledgerNeed))
            {
                earliestDownstreamStart = ledgerNeed;
                needBasis = "LEDGER";
            }
            // 2026-12-12（0号位 v1.8 I-2）：**只增归因、不改判定**——
            //   若该边在共享供给账里有记录、但本次算不出齐套时点（回退 upEnd），
            //   报文显式标 UNPROVEN，使「具体 Task 硬依赖」与「必要量/来源未证」可区分。
            var sharedSupplyUnproven = needBasis == "UPEND"
                && constraints is not null
                && parentKey is { } spKey && childKey is { } scKey
                && constraints.SharedSupplyCommittedByEdge.ContainsKey((spKey, scKey));

            if (downstreamTask.PlannedStartTime < earliestDownstreamStart)
            {
                // 2026-12-08：失败前把该边的台账明细整段附上（只此一次，不进热路径）。
                var ledgerDiagnostic = constraints is not null && request is not null
                    && parentKey is { } diagParent && childKey is { } diagChild
                        ? DescribeLedgerEdge(constraints, request, tasks, (diagParent, diagChild), needBasis == "LEDGER",
                                             landedOriginalShareByDemand)
                        : string.Empty;

                // 2026-12-16：违例下游需求带出，供调用方局部隔离（不影响判定与报文）。
                if (violatingDownstreamSink is not null
                    && downstreamTask.SourceDraftId is string violatingDownKey
                    && !string.IsNullOrEmpty(violatingDownKey))
                {
                    violatingDownstreamSink.Add(violatingDownKey);
                }

                return new ValidationResult
                {
                    IsValid = false,
                    // 2026-10-28：追加两侧身份（源需求 / 执行批键 / 工序 / 路线），用于区分
                    //   ①「真·floor 漏算」（同源同批，工序不同）
                    //   ②「依赖配对错位」（`GenerateTaskDependencies` 等数量按下标配对，而列表按压实后的
                    //      `PlannedStartTime` 重排 ⇒ 批间交叉）—— 后者两侧的批键必然不同。
                    //   原文本前缀一字未动（`grep LPS.APS.Tests` 证无测试钉该串）。
                    ErrorMessage = $"DEPORD|down={downstreamTask.FinalDraftId}|downStart={downstreamTask.PlannedStartTime:yyyy-MM-dd HH:mm:ss}|downSrc={downstreamTask.SourceDraftId}|downBatch={downstreamTask.ExecutionBatchDraftKey ?? "-"}|downOp={downstreamTask.StageCode}/{downstreamTask.OperationCode}|downRoute={downstreamTask.RouteCode}/{downstreamTask.PathId}"
                   + $"|up={upstreamTask.FinalDraftId}|upEnd={upstreamTask.PlannedEndTime:yyyy-MM-dd HH:mm:ss}|upSrc={upstreamTask.SourceDraftId}|upBatch={upstreamTask.ExecutionBatchDraftKey ?? "-"}|upOp={upstreamTask.StageCode}/{upstreamTask.OperationCode}|upRoute={upstreamTask.RouteCode}/{upstreamTask.PathId}"
                   + $"|lag={dep.LagTime}"
                   // 实际比较对象（不再只给 upEnd 让人误判）：
                   + $"|need={earliestDownstreamStart:yyyy-MM-dd HH:mm:ss}|basis={needBasis}"
                   + (sharedSupplyUnproven ? "|sharedSupply=UNPROVEN(noLedgerReady)" : string.Empty)
                   // P2 当次下界并排输出（缺失记 "-"，不猜）：
                   + $"|downFloor={(demandFloor is not null && downstreamTask.SourceDraftId is string floorKey && demandFloor.TryGetValue(floorKey, out var floorAt) ? floorAt.ToString("yyyy-MM-dd HH:mm:ss") : "-")} "
                   + $"TaskDependency违反时间约束: 下游Task {downstreamTask.FinalDraftId} 开始时间 {downstreamTask.PlannedStartTime:yyyy-MM-dd HH:mm:ss} 早于"
                   + (needBasis == "LEDGER"
                       ? $"共享供给台账齐套时点 {earliestDownstreamStart:yyyy-MM-dd HH:mm:ss}（Lag {dep.LagTime} 已含；上游Task {upstreamTask.FinalDraftId} 结束时间 {upstreamTask.PlannedEndTime:yyyy-MM-dd HH:mm:ss} 仅供对照，不是本次判定基准）"
                       : $"上游Task {upstreamTask.FinalDraftId} 结束时间 {upstreamTask.PlannedEndTime:yyyy-MM-dd HH:mm:ss} + Lag {dep.LagTime}分钟")
                                   + $"｜上游[{upstreamTask.StageCode}/{upstreamTask.OperationCode} 源={upstreamTask.SourceDraftId} 批={upstreamTask.ExecutionBatchDraftKey ?? "null"} 路线={upstreamTask.RouteCode}/{upstreamTask.PathId}]"
                                   + $"｜下游[{downstreamTask.StageCode}/{downstreamTask.OperationCode} 源={downstreamTask.SourceDraftId} 批={downstreamTask.ExecutionBatchDraftKey ?? "null"} 路线={downstreamTask.RouteCode}/{downstreamTask.PathId}]"
                                   // 2026-12-08：台账明细整段（为空 = 未传 constraints/request，行为同改前）。
                                   + ledgerDiagnostic
                };
            }
        }

        return null;
    }

    /// <summary>
    /// 失败时把该边的共享供给台账明细整段打进报文（2026-12-08）。
    ///
    /// <para><b>为什么要有它</b>：PV999726 的 DEPORD 失败串只打印了 `upEnd`，而实际比较的是
    /// 「台账齐套时点」；台账里有哪些供给事件、别的父件占了多少、`required` 取的是哪个量，
    /// 全都没落盘 ⇒ 只能靠推。本条把这些一次性打出来，让**一条报文自己说清原因**。</para>
    ///
    /// <para><b>边界</b>：只在失败返回前调用**一次**，不进任何热路径；只读、不改任何状态；
    /// 每段最多 8 项，超出记 `+n`；文本里的 `|` 会被替换掉，不破坏报文的分列结构。</para>
    /// </summary>
    private static string DescribeLedgerEdge(
        ConstraintContext constraints,
        DomainSolveRequest request,
        List<FinalTaskDraft> tasks,
        (string Parent, string Child) pair,
        bool ledgerHadPair,
        IReadOnlyDictionary<string, decimal>? landedOriginalShareByDemand = null)
    {
        const int Limit = 8;

        static string San(string? s) => string.IsNullOrEmpty(s)
            ? "-"
            : s.Replace('|', '/').Replace('｜', '/').Replace('\r', ' ').Replace('\n', ' ');

        static string Q(decimal v) => v.ToString("0.####", CultureInfo.InvariantCulture);
        static string T(DateTime t) => t.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

        var edgeCount = constraints.CrossMaterialEdges.TryGetValue(pair, out var edgeList) ? edgeList.Count : 0;
        var edge = edgeCount > 0 ? edgeList![0] : null;
        var committedEdge = constraints.SharedSupplyCommittedByEdge.TryGetValue(pair, out var ce) ? ce : 0m;
        var committedChild = constraints.SharedSupplyConsumedQty.TryGetValue(pair.Child, out var cc) ? cc : 0m;
        // 与判定同源（0号位 v2.24 §2.2 / v2.29 §2.4）：有合法已落份额 ⇒ 用它的推导值；
        //   **没有 ⇒ 整条边需求**（台账已提交量不得把它调小）。`reqBasis` 随报文输出，
        //   避免「报文 50、判定按 20」的分叉。
        var landedRequiredForDiagnostic = 0m;
        if (edge is not null && landedOriginalShareByDemand is not null)
        {
            var landedByEdge = BuildLandedRequiredByEdge(request, constraints, landedOriginalShareByDemand);
            if (landedByEdge.TryGetValue(pair, out var landedRequired))
            {
                landedRequiredForDiagnostic = landedRequired;
            }
        }
        var required = edge is null
            ? 0m
            : SharedSupplyLedger.RequiredQtyForEdge(edge.RequiredQty, landedRequiredForDiagnostic);
        var reqBasis = landedRequiredForDiagnostic > 0m ? "LANDED" : "EDGE";

        var index = SharedSupplyLedger.SupplyLedgerIndex.Build(constraints);
        var byParentSource = index.ForChild(pair.Child);
        // 0号位 v1.47 §2.2「P2/P4/P5 使用一致约束」：失败报文里的时间线必须与**判定时**同源。
        //   判定路径（`TryComputeReadyTimesBySource`）传了 constraints（含「前段产出 + 适用 LT」事件）；
        //   若这里漏传，报文会少掉那批 TASK 事件 ⇒ 人看到的事件列表与真实门槛不是同一份。
        var timeline = SharedSupplyLedger.BuildTimelineForDemand(request, tasks, pair.Child, constraints);
        var available = SharedSupplyLedger.AvailableAfterOthers(index, pair.Child, pair.Parent, timeline);
        var reached = SharedSupplyLedger.EarliestReach(available, required);

        // 与判定同源（审查 2026-12-09 LOW）：判定用的是**本父足迹**，不是池子。
        //   这里把两者都输出 —— 否则「reached 有值」会被读成「本父能齐套」，
        //   而真实失败可能是 ownTotal < required（账本漏扣）。
        var ownResolved = TryComputeParentOwnReach(
            timeline, byParentSource, pair.Parent, required, 0.0001m,
            out var reachedOwn, out var ownTotal, out var ownFailReason);

        var sb = new System.Text.StringBuilder(768);
        sb.Append("|LGR{parent=").Append(San(pair.Parent))
          .Append(",child=").Append(San(pair.Child))
          .Append(",edges=").Append(edgeCount)
          .Append(",req=").Append(edge is null ? "-" : Q(edge.RequiredQty))
          .Append(",lag=").Append(edge is null ? "-" : Q(edge.LagMinutes))
          .Append(",committedEdge=").Append(Q(committedEdge))
          .Append(",committedChild=").Append(Q(committedChild))
          .Append(",required=").Append(Q(required))
          .Append(",reqBasis=").Append(reqBasis)
          .Append(",hadPair=").Append(ledgerHadPair ? 1 : 0)
          // 池口径（仅供对照；判定不用它）
          .Append(",reached=").Append(reached is { } reachedAt ? T(reachedAt) : "null")
          // 判定口径（本父足迹）：null = 足迹不足以达到 required；UNRESOLVED = 账本错位
          .Append(",reachedOwn=").Append(!ownResolved
              ? "UNRESOLVED:" + ownFailReason   // SOURCE_NOT_LIVE / CAPACITY_EXCEEDED
              : reachedOwn is { } ro ? T(ro) : "null")
          .Append(",ownTotal=").Append(Q(ownTotal))
          .Append('}');

        // 本父件逐来源份额：决定「最后一笔落在哪个供给事件」，是时点偏晚的第一嫌疑。
        sb.Append("|LGR{mine=");
        var mineCount = 0;
        foreach (var kv in byParentSource)
        {
            if (!string.Equals(kv.Key.Parent, pair.Parent, StringComparison.Ordinal)) continue;
            if (mineCount >= Limit) { sb.Append("+more"); break; }
            if (mineCount++ > 0) sb.Append(';');
            sb.Append(San(kv.Key.Source)).Append(':').Append(Q(kv.Value));
        }
        if (mineCount == 0) sb.Append('-');
        sb.Append('}');

        // 其他父件：谁把早期供给事件吃掉了（时点偏晚的第二嫌疑）。
        sb.Append("|LGR{others=");
        var otherCount = 0;
        foreach (var kv in byParentSource)
        {
            if (string.Equals(kv.Key.Parent, pair.Parent, StringComparison.Ordinal)) continue;
            if (otherCount >= Limit) { sb.Append("+more"); break; }
            if (otherCount++ > 0) sb.Append(';');
            sb.Append(San(kv.Key.Parent)).Append('@').Append(San(kv.Key.Source)).Append(':').Append(Q(kv.Value));
        }
        if (otherCount == 0) sb.Append('-');
        sb.Append('}');

        // 子件供给时间线（时间序）：`TASK:…` = 本次排出来的产出，`LINEAGE:…` = 输入侧供给事实。
        sb.Append("|LGR{ev=");
        if (timeline.Count == 0) sb.Append('-');
        for (var i = 0; i < timeline.Count && i < Limit; i++)
        {
            if (i > 0) sb.Append(';');
            sb.Append(T(timeline[i].At)).Append('@').Append(San(timeline[i].SourceId)).Append(':').Append(Q(timeline[i].Qty));
        }
        if (timeline.Count > Limit) sb.Append(";+").Append(timeline.Count - Limit);
        sb.Append('}');

        // 扣掉其他父件后的可用量：`EarliestReach` 就是在这一串上找齐套点。
        sb.Append("|LGR{av=");
        if (available.Count == 0) sb.Append('-');
        for (var i = 0; i < available.Count && i < Limit; i++)
        {
            if (i > 0) sb.Append(';');
            sb.Append(T(available[i].At)).Append('@').Append(San(available[i].SourceId)).Append(':').Append(Q(available[i].Qty));
        }
        if (available.Count > Limit) sb.Append(";+").Append(available.Count - Limit);
        sb.Append('}');

        return sb.ToString();
    }

    /// <summary>
    /// 测试钩子：跑 `ValidateHardResult` 的第 7 项（TaskDependency 越序检查），
    /// **逐字同一份** <see cref="CheckTaskDependencies"/>。返回 null = 通过，否则为失败文本。
    /// </summary>
    internal static string? CheckTaskDependenciesForTest(
        List<FinalTaskDraft> tasks,
        List<FinalTaskPeggingDraft> taskDependencies)
        => CheckTaskDependencies(tasks, taskDependencies)?.ErrorMessage;

    /// <summary>
    /// 测试钩子（带台账）：验证「台账齐套时点覆盖 upEnd」这条分支的判定与**报文基准**。
    /// 与生产同一份实现，不另写公式。
    /// </summary>
    internal static string? CheckTaskDependenciesForTest(
        List<FinalTaskDraft> tasks,
        List<FinalTaskPeggingDraft> taskDependencies,
        IReadOnlyDictionary<(string Parent, string Child), DateTime>? ledgerReady,
        IReadOnlyDictionary<string, DateTime>? demandFloor = null,
        // 2026-12-08：传了这两项才输出 `|LGR{…}` 台账明细段。
        ConstraintContext? constraints = null,
        DomainSolveRequest? request = null)
        => CheckTaskDependencies(tasks, taskDependencies, ledgerReady, demandFloor, constraints, request)?.ErrorMessage;

    /// <summary>
    /// 测试钩子：按**原始**入参重建 `ConstraintContext`（= Phase1 本身，实测 3.6 秒）。
    /// Phase5 快照只存 `request.json`，不存这个 30 多字段的内部上下文。
    /// </summary>
    internal static ConstraintContext BuildConstraintsForTest(DomainSolveRequest request)
        => new PhaseOneConstraintBuilder().BuildConstraints(request);

    /// <summary>
    /// 第4轮Item 10：Phase5最终硬约束校验（§十一）
    /// 验证FinalTask结果是否违反硬约束
    /// 第5轮修复：增加TaskDependency校验
    /// </summary>
    /// <summary>
    /// **Phase5 硬互斥冲突的逐任务明细**（2026-10-31，应 2号位《FAMILY_X 整域求解失败》§9.2）。
    ///
    /// <para>为什么要有：冲突只抛一行字符串、且 A 路把整份 FinalTask 清空 ⇒ Task 表零行，
    /// 事后任何反查都无据可依，只能靠「16:59:56 → 15:47:06」反推「跨了几天」，判别成本极高。
    /// 把涉事任务的属性直接写进消息，下一次同类失败一眼就能分开：
    /// 是任务本身长、还是换型把起点推前了、还是时间戳根本不落在本次排程窗内。</para>
    ///
    /// <para><b>字段口径（别把死字段当依据）</b>：</para>
    /// <list type="bullet">
    ///   <item>`EffProc` = `EffectiveProcessMinutes`（**有效加工**，不含 Setup、不含窗间中断）。
    ///     判「任务本身是不是超长」看这个，**不要看** `Duration`。</item>
    ///   <item>`Duration` = `FinalTaskDraft.Duration`。该字段在求解侧**从不被计算**
    ///     （全仓 `LPS.APS.Scheduling` 只有 `PhaseFourLocalRepair.cs:1902` 原样搬运上游值）
    ///     ⇒ 输出 `null` 是正常的，不代表漏填。留着只为一眼确认它确实是空。</item>
    ///   <item>`OccStart` = `PlannedStart − Setup`，与本项判据用的是**同一个算式**（不是另算一套）。</item>
    ///   <item>`SpanMin` = `PlannedEnd − OccStart`，即**真实占用跨度**（含窗间非工作时间）。
    ///     它比 `EffProc` 大多少，就是跨窗/跨非工作时段拉长了多少。</item>
    ///   <item>`AllocSeq` = 该任务所属需求的 `AllocationSequence`。⚠ **不是任务自身的字段** ——
    ///     `FinalTaskDraft` 上**没有** `AllocationSequence`（已 grep 确认）；这里按
    ///     `SourceDraftId`（= `LogicalDemandKey`，见 `PhaseTwoInitialScheduler.cs:4954`）回查需求得到。
    ///     查不到就写 `-`，不编造。</item>
    /// </list>
    /// </summary>
    private static string DescribeConflictTask(
        FinalTaskDraft task,
        IReadOnlyDictionary<string, long> allocationSeqByDemandKey)
    {
        var occStart = task.PlannedStartTime.AddMinutes(-(double)task.SetupTime);
        var allocSeq = allocationSeqByDemandKey is not null
                       && allocationSeqByDemandKey.TryGetValue(task.SourceDraftId, out var seq)
            ? seq.ToString()
            : "-";

        var effProc = task.EffectiveProcessMinutes is { } ep ? ep.ToString("F2") : "null";
        var duration = task.Duration is { } d ? d.ToString("F2") : "null";

        return $"FinalDraftId={task.FinalDraftId}"
             + $";SourceDraftId={task.SourceDraftId}"
             + $";Stage={task.StageCode}/{task.OperationCode}"
             + $";MaterialId={task.MaterialId}"
             + $";Qty={task.Quantity:F3}"
             + $";PlanQty={task.PlannedProcessQty:F3}"
             + $";EffProcMin={effProc}"
             + $";SetupMin={task.SetupTime:F2}"
             + $";DurationMin={duration}"
             + $";OccStart={occStart:yyyy-MM-dd HH:mm:ss}"
             + $";Start={task.PlannedStartTime:yyyy-MM-dd HH:mm:ss}"
             + $";End={task.PlannedEndTime:yyyy-MM-dd HH:mm:ss}"
             + $";SpanMin={(task.PlannedEndTime - occStart).TotalMinutes:F1}"
             + $";AllocSeq={allocSeq}";
    }

    /// <summary>
    /// 2026-11-11 P0-04 第 8 项**三层闭合**（0号位《APS V1｜0号位对FAMILY_CYL P0-04与多Routing数量闭合问题的审核判定及一次性成套整改指令 v1.0》§3）。
    ///
    /// <para><b>为什么要重写</b>：旧实现按 <c>(Demand, Stage, OperationCode)</c> 聚合后要求每道工序都等于
    ///   <c>Demand.NetOutputQty</c>。当一条需求拆成两个执行批、两批选择**不同的合法互斥 Path**（工序集合不同）时，
    ///   每道工序天然只承担总量的一部分 ⇒ 必然误判。冻结《04_APS核心排产全流程走查 V3.32》`:189` 明文
    ///   「允许 EB001→Route A/Path1、EB002→Route B/Path2」⇒ 旧判据与冻结冲突。</para>
    ///
    /// <para><b>三层各自独立，缺一不可</b>（0号位 §3.1）：</para>
    /// <list type="bullet">
    ///   <item><b>L2 执行批完整链</b>：以 <c>(LogicalDemandKey, StageCode, SEB)</c> 为主核证域；
    ///        同批内 <c>RouteCode+PathId</c> 必须一致（否则 <c>BATCH_ROUTE_MIXED</c>），
    ///        <c>StageExecutionBatchQty</c> 同批必须一致。</item>
    ///   <item><b>L1 需求/Stage 净量</b>：**每批净产出只计一次**，按 <c>(Demand, Stage)</c> 汇总后与
    ///        <c>EligibleStageDemandQty</c> 比：已排需求严格相等；未排需求允许小于但**绝不允许大于**。</item>
    ///   <item><b>L3 工序份额</b>：对一个已确定的批+Path，每个工序在该批内的 ΣTask份额 = 该批净产出。</item>
    /// </list>
    ///
    /// <para><b>⚠ 数量口径边界</b>：<c>EligibleStageDemandQty</c> 取 <c>request.StageProcessQuantities.PlannedProcessQty</c>
    ///   （该字段注释为「投入侧，已按现行良率口径放大」），缺失时回落 <c>Demand.NetOutputQty</c>。
    ///   良率 ≠ 100% 时两者存在口径差，**已登记为待 2号位 确认项**，本方法不自行放大或缩小。</para>
    /// </summary>
    /// <summary>
    /// 仅供 `LPS.APS.Tests`（`InternalsVisibleTo`）使用：直接暴露私有
    /// <see cref="ValidateDemandStageClosure"/> —— C13「同一合法 A/B 批内两个 Operation 的**不同剩余量**」
    /// 只能在 **Task 级夹具**上构造（请求 DTO 无逐 OP 字段），故需要本钩子。
    /// 生产路径不变。
    /// </summary>
    internal string? ValidateDemandStageClosureForTest(
        List<FinalTaskDraft> tasks,
        DomainSolveRequest request,
        HashSet<string> unscheduledDemandKeys,
        Dictionary<string, List<(string DemandKey, decimal ShareQty)>> mergeLineage,
        ConstraintContext constraints)
    {
        var r = ValidateDemandStageClosure(tasks, request, unscheduledDemandKeys, mergeLineage, constraints, null);
        return r is null ? null : (r.IsValid ? null : r.ErrorMessage);
    }

    private ValidationResult? ValidateDemandStageClosure(
        List<FinalTaskDraft> tasks,
        DomainSolveRequest request,
        HashSet<string> unscheduledDemandKeys,
        Dictionary<string, List<(string DemandKey, decimal ShareQty)>> mergeLineage,
        ConstraintContext constraints,
        HashSet<string>? materialRemovedDemandKeys = null)
    {
        var demandByKey = request.LogicalProductionDemands
            .GroupBy(d => d.LogicalDemandKey)
            .ToDictionary(g => g.Key, g => g.First());

        // 0号位 v1.7（2026-11-19）：本层 L1/L3 的构成同样按「执行批 × 工序」占比分摊 Q_raw，
        //   与 `BuildTerminalContributions` / check#8 同一口径（否则三道校验对同一 Task 给出不同数量）。
        var execQtyByBatchOpForClosure = BuildExecQtyByBatchOp(tasks, constraints);

        // ⚠ `StageProcessQuantities` 不再参与本层计算：
        //   ① 它的 `PlannedProcessQty` 是**投入侧（含良率放大）**，不能当净需求量（实测 37.3737 vs 37）；
        //   ② 它按**BOM 全链**登记 Stage，不等于本次选中 Path 的 Stage 集合（实测 `999487_1` 的 `TJ_FINAL`）。
        //   `EligibleStageDemandQty` 改用 `Demand.NetOutputQty`（需求级净量），见下方注释。

        // ── L2 第一步：按 (Demand, Stage, SEB) 收集 Task 及其**本需求份额** ──
        //   用 `GetTaskDemandComposition`（含 merge 血缘），不用 `Task.Quantity`
        //   —— 合批 Task 的 Quantity 是多需求之和，直接用会误判。
        var batchMembers = new Dictionary<(string Demand, string Stage, string Seb), List<(FinalTaskDraft Task, decimal DemandQty)>>();
        var order = new List<(string Demand, string Stage, string Seb)>();

        string? firstError = null;

        foreach (var task in tasks)
        {
            if (task.IsVirtual) continue;   // 虚拟节点（StageTimingNode）非生产载体
            var seb = task.StageExecutionBatchDraftKey ?? task.ExecutionBatchDraftKey ?? "(no-seb)";
            var composition = GetTaskDemandComposition(task, demandByKey, mergeLineage, constraints.RawBatchNetByExecutionBatchKey, execQtyByBatchOpForClosure, constraints);
            if (composition.Count == 0)
            {
                // P0-04-C（2026-11-17 0号位 v1.1 §3.1）：血缘不可证 —— SourceDraftId 未知且无 merge 份额
                //   ⇒ 该 Task 数量无归属，不得静默消失、不得混批放行。
                firstError ??= $"BATCH_LINEAGE_UNTRUSTED: Task {task.FinalDraftId} 血缘不可证（SourceDraftId={task.SourceDraftId} 未知且无 merge 份额），数量 {task.Quantity} 无归属";
                continue;
            }
            foreach (var (compositionDemand, qty) in composition)
            {
                var key = (compositionDemand.LogicalDemandKey, task.StageCode ?? string.Empty, seb);
                if (!batchMembers.TryGetValue(key, out var list))
                {
                    list = new List<(FinalTaskDraft, decimal)>();
                    batchMembers[key] = list;
                    order.Add(key);
                }
                list.Add((task, qty));
            }
        }

        // ── L2 第二步 + L3：逐批校验 Path 一致性、编制量一致性、工序份额闭合 ──
        //   batchNet = 该批的净产出（每批只计一次，供 L1 汇总）
        var batchNet = new Dictionary<(string Demand, string Stage, string Seb), decimal>();

        foreach (var key in order)
        {
            var members = batchMembers[key];

            // L2-a：同批内真实 Path 必须一致
            var routeCodes = new HashSet<string>(StringComparer.Ordinal);
            var pathIds = new HashSet<long?>();
            foreach (var (t, _) in members)
            {
                routeCodes.Add(t.RouteCode ?? string.Empty);
                pathIds.Add(t.PathId);
            }
            if (routeCodes.Count > 1 || pathIds.Count > 1)
            {
                firstError ??= $"BATCH_ROUTE_MIXED: 需求 {key.Demand} Stage {key.Stage} 执行批 {key.Seb} "
                    + $"内混入多条 Path（RouteCode=[{string.Join(",", routeCodes)}] PathId=[{string.Join(",", pathIds)}]）"
                    + " —— 一个 Execution Batch 只能绑定一条完整 RouteCode+PathId";
                continue;
            }

            // L2-b：同批 StageExecutionBatchQty 必须一致（有值时）
            var declaredBatchQty = new HashSet<decimal>();
            foreach (var (t, _) in members)
            {
                if (t.StageExecutionBatchQty is { } v) declaredBatchQty.Add(v);
            }
            if (declaredBatchQty.Count > 1)
            {
                firstError ??= $"BATCH_QTY_INCONSISTENT: 需求 {key.Demand} Stage {key.Stage} 执行批 {key.Seb} "
                    + $"内 StageExecutionBatchQty 不一致（[{string.Join(",", declaredBatchQty)}]）";
                continue;
            }

            // L2-a2（2026-11-21 C07 补口）：批声明的 (RouteCode, PathId) 必须是该物料**真实存在**的路径。
            //   0号位《P0-04 MultiRouting Review》§3 第 2 条逐字：「先校验每个 Batch 对应的**完整合法真实 Path**、
            //   Stage批身份和份额」⇒ 身份不可证的 Path **不得放行**（旧实现此处 skip ⇒ 同批引用不存在的 Path 被放过）。
            //   物料整体无路由图（`Count == 0` / 无该物料条目）⇒ **不判**：无 Routing 需求由未排出口承担，不能在此误杀。
            var batchRouteCode = routeCodes.First();
            var batchPathIdRaw = pathIds.First();
            if (!string.IsNullOrEmpty(batchRouteCode)
                && batchPathIdRaw is long batchPathIdLong
                && batchPathIdLong >= int.MinValue && batchPathIdLong <= int.MaxValue
                && demandByKey.TryGetValue(key.Demand, out var pathDemand)
                && constraints.RoutingGraphs.TryGetValue(pathDemand.MaterialId, out var graphsOfMaterial)
                && graphsOfMaterial.Count > 0
                && !graphsOfMaterial.ContainsKey(new RoutePathKey(batchRouteCode, (int)batchPathIdLong)))
            {
                firstError ??= $"BATCH_ROUTE_UNKNOWN: 需求 {key.Demand} Stage {key.Stage} 执行批 {key.Seb} "
                    + $"引用**不存在**的 Path（RouteCode={batchRouteCode} PathId={batchPathIdRaw}）"
                    + $"—— 该物料真实路径只有 [{string.Join(",", graphsOfMaterial.Keys)}]";
                continue;
            }

            // L3：按工序聚合本需求份额
            var byOp = new Dictionary<string, decimal>(StringComparer.Ordinal);
            foreach (var (t, qty) in members)
            {
                var op = t.OperationCode ?? string.Empty;
                byOp.TryGetValue(op, out var acc);
                byOp[op] = acc + qty;
            }

            // ── L3：**A/B 既有执行批 与 C 新批必须分支**（0号位 v1.3 §2.1 第 4 条逐字：
            //   「C桶完整Path原则与A/B真实起点/执行事实必须分支校验。**不得对A/B全部OP强制等于单一
            //     `BatchNetOutputQty`**；也不能直接删除A/B的L3硬验算而造成静默放行。缺少可信OP份额时，
            //     返回可定位的显式未验证/失败结果，**不能伪造相等或按0跳过**」）
            //
            //   · C 新批：本次新形成的可执行批，各工序承接同一份新净量 ⇒ **等量是构造事实**，照旧硬校验。
            //   · A/B 既有批：同一执行批沿工序流动，各工序的**已完成/锁定/未来剩余量本就允许不同**
            //     （v1.3 §二：「同批各Operation剩余加工量可因实际报工及良率不同；**不能为通过校验把每道OP改成同量**」）。
            //     ⇒ 逐工序对照**该工序自己的**既有执行事实（`ExecutionConstraint` 按 (DraftId,Stage,Operation) 定位）；
            //       任一工序缺可信份额 ⇒ 记 `BATCH_OP_QTY_UNVERIFIED` 显式未验证，**既不伪造相等也不按 0 跳过**。
            //
            //   ⚠ **不能**用 `StageExecutionBatchQty` 做量值：那是**整批**的量（合批时含其他需求的份额，
            //     M_01 实测：整批 50 = A30+B20，而需求 B 的净产出份额是 20）⇒ 拿它比会把合法合批判死。
            //   桶身份只认 `IsContinuation` / `NoSplitMerge`（Phase2 `CanSplitOrMerge` 同源判据）。
            var isAbBucket = demandByKey.TryGetValue(key.Demand, out var bucketDemand)
                             && (bucketDemand.IsContinuation || bucketDemand.NoSplitMerge);

            if (isAbBucket)
            {
                // 批净产出：按 P0-03 同一推导取**各工序持有量的最大值**
                //   （单执行批数量 Q 沿工序流动时任一工序持有量 ≤ Q，且整批必在某工序被完整持有）
                //   —— **不把某一道 OP 当作整批净量**（v1.3 §2.2 明判「最后一道OP=净量」无已冻依据）。
                decimal abNet = 0m;
                foreach (var kv in byOp) { if (kv.Value > abNet) abNet = kv.Value; }
                batchNet[key] = abNet;

                var expectedByOp = new Dictionary<string, decimal>(StringComparer.Ordinal);
                var unverifiedOps = new List<string>();
                foreach (var op in byOp.Keys)
                {
                    if (constraints.LockedTasks.TryGetValue((key.Demand, key.Stage, op), out var locked)
                        && (locked.LockedNetOutputQty ?? locked.LockedQuantity) is { } fact)
                    {
                        expectedByOp[op] = fact;
                    }
                    else
                    {
                        unverifiedOps.Add(op);
                    }
                }

                if (unverifiedOps.Count == 0)
                {
                    foreach (var kv in byOp)
                    {
                        if (Math.Abs(kv.Value - expectedByOp[kv.Key]) > 0.001m)
                        {
                            firstError ??= $"BATCH_OP_QTY_MISMATCH: 需求 {key.Demand} Stage {key.Stage} 执行批 {key.Seb} "
                                + $"工序 {kv.Key} 份额={kv.Value} ≠ 该工序既有执行事实={expectedByOp[kv.Key]}"
                                + "（A/B 批逐工序对照，不要求各工序等量）";
                        }
                    }
                }
                else
                {
                    constraints.TraceNotes.Add(new SolveTraceNote
                    {
                        Key = key.Demand,
                        ReasonCode = "BATCH_OP_QTY_UNVERIFIED",
                        Message = $"A/B 执行批逐工序份额**无法核证**：需求 {key.Demand}｜Stage {key.Stage}｜批 {key.Seb}"
                                + $"｜已排份额=[{string.Join(",", byOp.Select(kv => $"{kv.Key}={kv.Value}"))}]"
                                + $"｜缺既有执行事实的工序=[{string.Join(",", unverifiedOps)}]"
                                + "（不伪造相等、不按 0 跳过；逐 OP 剩余量载体缺口见《1↔2 连续性输入合同核证单》）",
                        Level = "Warning"
                    });
                }
            }
            else
            {
                // C 新批：本次新形成的批，各工序承接同一份新净量 ⇒ 等量校验成立。
                decimal net = 0m;
                foreach (var kv in byOp) { net = kv.Value; break; }
                batchNet[key] = net;

                foreach (var kv in byOp)
                {
                    if (Math.Abs(kv.Value - net) > 0.001m)
                    {
                        firstError ??= $"BATCH_OP_QTY_MISMATCH: 需求 {key.Demand} Stage {key.Stage} 执行批 {key.Seb} "
                            + $"工序 {kv.Key} 份额={kv.Value} ≠ 该批净产出={net}";
                    }
                }
            }
        }

        // ── P0-04-A/B（2026-11-17 0号位 v1.1 §3.1）：应有 Operation / Stage 完全缺失 ──
        //   按选定 Route+Path、从需求 StartStage/StartOperation **裁剪后的工序集**检查「应有而缺失」
        //   （不能直接枚举整张图：切片/延续需求在起点之前的工序本来就合法不排）。
        //   无路由图（测试夹具 / 无 Routing 需求）⇒ 跳过，不误伤。
        var requiredStagesByDemand = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var presentStagesByDemand = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var croppedOpsCache = new Dictionary<(string Demand, string Route, long Path), List<OperationNode>>();

        foreach (var key in order)
        {
            var members = batchMembers[key];
            var routeCode = members[0].Task.RouteCode;
            var pathId = members[0].Task.PathId;
            if (string.IsNullOrEmpty(routeCode) || pathId is null) continue;
            if (!demandByKey.TryGetValue(key.Demand, out var graphDemand)) continue;
            if (!constraints.TryGetRoutingGraph(graphDemand.MaterialId, routeCode, pathId, out var graph) || graph is null)
            {
                continue;
            }

            // 从需求起点裁剪后的必需工序集，按 (Demand, Route, Path) 缓存。
            var cacheKey = (key.Demand, routeCode, pathId.Value);
            if (!croppedOpsCache.TryGetValue(cacheKey, out var croppedOps))
            {
                croppedOps = PhaseTwoInitialScheduler.GetOperationsFromStage(
                    graphDemand.StartStageCode ?? string.Empty,
                    graphDemand.StartOperationCode,
                    graph, constraints, out _,
                    graphDemand.RequiredStageCode);
                croppedOpsCache[cacheKey] = croppedOps;
            }

            // A：本批 Stage 的必需工序都必须有 Task（多合法 Path 工序集合不同 ⇒ 只对照本路径）。
            var presentOps = new HashSet<string>(StringComparer.Ordinal);
            foreach (var m in members) presentOps.Add(m.Task.OperationCode ?? string.Empty);
            foreach (var op in croppedOps)
            {
                if (!string.Equals(op.StageCode ?? string.Empty, key.Stage, StringComparison.Ordinal)) continue;
                if (presentOps.Contains(op.OperationCode ?? string.Empty)) continue;
                firstError ??= $"BATCH_OP_MISSING: 需求 {key.Demand} Stage {key.Stage} 执行批 {key.Seb} 缺失应有工序 {op.OperationCode}（Route={routeCode} Path={pathId}）";
            }

            // B 准备：该需求选定路径的必需 Stage 全集 + 已有 Stage 全集。
            if (!requiredStagesByDemand.TryGetValue(key.Demand, out var reqStages))
            {
                reqStages = new HashSet<string>(StringComparer.Ordinal);
                requiredStagesByDemand[key.Demand] = reqStages;
            }
            if (!presentStagesByDemand.TryGetValue(key.Demand, out var presStages))
            {
                presStages = new HashSet<string>(StringComparer.Ordinal);
                presentStagesByDemand[key.Demand] = presStages;
            }
            foreach (var op in croppedOps) reqStages.Add(op.StageCode ?? string.Empty);
            presStages.Add(key.Stage);
        }

        // B：必需 Stage 缺失（未排需求由 Unscheduled 出口承担，已排需求缺失 Stage 即失败）。
        foreach (var kv in requiredStagesByDemand)
        {
            if (unscheduledDemandKeys.Contains(kv.Key)
                || (materialRemovedDemandKeys?.Contains(kv.Key) ?? false)) continue;   // 含 check#5 缺料剔除的需求，同样不验「缺失必需 Stage」
            presentStagesByDemand.TryGetValue(kv.Key, out var ps);
            var missingStages = kv.Value.Where(s => ps is null || !ps.Contains(s)).ToList();
            if (missingStages.Count > 0)
            {
                firstError ??= $"DEMAND_STAGE_QTY_GAP: 需求 {kv.Key} 缺失必需 Stage [{string.Join(",", missingStages)}]";
            }
        }

        // ── L1：按 (Demand, Stage) 汇总**每批净产出一次**，与该 Stage 的合法量比 ──
        var netByDemandStage = new Dictionary<(string Demand, string Stage), decimal>();
        foreach (var kv in batchNet)
        {
            var k = (kv.Key.Demand, kv.Key.Stage);
            netByDemandStage.TryGetValue(k, out var acc);
            netByDemandStage[k] = acc + kv.Value;
        }

        // ── L1 核证域：**只收「实际有批的 (Demand, Stage)」** ──
        //   ⚠ 实测（FAMILY_CYL `999487_1`）：`StageProcessQuantities` 里登记了 `TJ_FINAL`，
        //     但该需求本次选中路径根本不走 `TJ_FINAL` ⇒ 一条 Task 都没有。
        //     若把「登记的 Stage」也纳入核证域，就会要求它为 0 的产出配一个不存在的应排量 ⇒ 误报 Gap。
        //     登记的 Stage 集合是**按 BOM 全链**给的，不等于本次选中 Path 的 Stage 集合。
        //   ⇒ 核证域收「实际有批的」；**完全没排的 Stage 不在此层检测** ——
        //     按 0号位 §3.1 L1 原文，那种情形需要「明确记录的 `UnscheduledStageQty`」，
        //     而契约当前**没有该载体**（已登记待 2号位 提供）。缺批的需求整体会进
        //     `unscheduledDemandKeys`（Phase3 按「有没有 Task」判定），由未排出口承担，不会在此漏放。
        var domainSet = new HashSet<(string Demand, string Stage)>(netByDemandStage.Keys);

        foreach (var (dk, stageCode) in domainSet)
        {
            if (string.IsNullOrEmpty(dk)) continue;
            if (!demandByKey.TryGetValue(dk, out var closureDemand)) continue;

            // ── `EligibleStageDemandQty` 取**需求级净量** `NetOutputQty` ──
            //   ⚠ **不能**用 `StageProcessQuantities.PlannedProcessQty`：该字段是**投入侧、已按良率放大**。
            //     实测（FAMILY_CYL `999487_1379`）：`PlannedProcessQty=37.3737`、净产出=37，良率≈99%
            //     ⇒ 拿投入量当净需求量比，会把**合法**结果判成 `DEMAND_STAGE_QTY_GAP`。
            //   多 Stage 时每个 Stage 都要加工整份净量（与输入一致：`999474_1` 的 TJ_ASSY / TJ_FINAL 都是 300）。
            //   ⚠ 登记待核：契约当前**没有**「Stage 级合法净量」载体（`PlannedProcessQty` 是投入侧）；
            //     本方法按 0号位 §3.1「无合法 Stage 数量载体时登记契约待核，不编造数量」，
            //     以需求净量代位，**不自行按良率折算**。待 2号位 提供合法 Stage 净量后改回。
            var eligible = closureDemand.NetOutputQty;
            if (eligible <= 0m) continue;

            netByDemandStage.TryGetValue((dk, stageCode), out var actual);

            var demandUnscheduled = unscheduledDemandKeys.Contains(dk)
                || (materialRemovedDemandKeys?.Contains(dk) ?? false);   // 含 check#5 缺料剔除的需求，同样按「未排定 ⇒ 允许 ≤」处置

            if (demandUnscheduled)
            {
                // 未排需求：允许小于，绝不允许大于
                if (actual > eligible + 0.001m)
                {
                    firstError ??= $"DEMAND_STAGE_QTY_OVER: 需求 {dk} Stage {stageCode} 未排定却超额产出 "
                        + $"实际={actual} > 应排={eligible}";
                }
            }
            else
            {
                // 已排需求：必须严格闭合
                if (Math.Abs(actual - eligible) > 0.001m)
                {
                    firstError ??= actual > eligible
                        ? $"DEMAND_STAGE_QTY_OVER: 需求 {dk} Stage {stageCode} 超额产出 实际={actual} > 应排={eligible}"
                        : $"DEMAND_STAGE_QTY_GAP: 需求 {dk} Stage {stageCode} 数量未闭合 实际={actual} < 应排={eligible}";
                }
            }
        }

        return firstError is null ? null : new ValidationResult { IsValid = false, ErrorMessage = firstError };
    }

    /// <summary>
    /// 收集一个需求涉及的 Stage 集合：优先取 <c>StageProcessQuantities</c> 中该需求登记的 Stage，
    /// 缺失时回落 <c>StageSequenceChains</c>（按物料）与需求的 <c>StartStageCode</c>。
    /// 只为闭合校验定域，不改任何排程输入。
    /// </summary>
    private static IEnumerable<string> CollectStagesForDemand(
        LogicalProductionDemand demand, DomainSolveRequest request)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);

        if (request.StageProcessQuantities is { Count: > 0 } spq)
        {
            foreach (var q in spq)
            {
                if (string.Equals(q.LogicalDemandKey, demand.LogicalDemandKey, StringComparison.Ordinal)
                    && !string.IsNullOrEmpty(q.StageCode) && seen.Add(q.StageCode))
                {
                    yield return q.StageCode;
                }
            }
        }

        if (seen.Count == 0 && !string.IsNullOrEmpty(demand.StartStageCode))
        {
            seen.Add(demand.StartStageCode);
            yield return demand.StartStageCode;
        }
    }

    private ValidationResult ValidateHardResult(
        List<FinalTaskDraft> tasks,
        List<AllocationTaskShare> allocationShares,
        List<FinalTaskPeggingDraft> taskDependencies,
        DomainSolveRequest request,
        ConstraintContext constraints,
        HashSet<string> unscheduledDemandKeys,
        Dictionary<string, List<(string DemandKey, decimal ShareQty)>> mergeLineage,
        IReadOnlyList<UnscheduledTaskResult> unscheduledTasks,
        // 2026-12-16（v1.9 §6.2 / H2）：PI 累计账及其逐需求归属的载体。
        //   局部撤销时据此精确扣回 PI 账；为 null（历史测试入口）⇒ 该段不执行，行为逐字不变。
        InitialScheduleResult? piLedgerSource = null)
    {
        Phase5ValidateProfiler.Reset();

        // 0号位 v1.7（2026-11-19）：执行批 × 工序 → 执行量合计（Phase4 再拆后按占比分摊 Q_raw）。
        //   本方法内 check#5（物料）与 check#8（物理闭合）共用同一份，保证两处构成口径一致。
        var execQtyByBatchOpForClosure = BuildExecQtyByBatchOp(tasks, constraints);

        // ── check #5（物料时序）「缺料→单条未排、其余继续」的收集变量（冻结 v1.42/v2.7 / v1.7 §41）──
        //   物料不足/未闭合的 Task 不整域废，而是整条剔除 + 其全部构成需求转未排（见下方 check #5 与末尾 `return true`）。
        var materialInsufficientTaskIds = new HashSet<string>(StringComparer.Ordinal);
        var materialInsufficientUnscheduled = new List<UnscheduledTaskResult>();
        // 有缺料剔除 Task 的**需求集合**（按被删 Task 的 SourceDraftId 取，**不依赖 share 是否存在**）——
        //   供三层数量闭合判「该需求已因缺料未排定 ⇒ 允许 Σ<NetOutput」。与 U 的数量（按被删 share 算）解耦。
        var materialRemovedDemandKeys = new HashSet<string>(StringComparer.Ordinal);

        // 1. N8-02 整改（2026-10-17）：验证每个 Allocation 的 **ΣShareQty ＋ ΣUnscheduledQty == ΣNetOutputQty**
        //    （改前为 `ΣShareQty == ΣNetOutputQty`）。
        //
        //   【为什么必须改】改前该式与生成侧 `closureTarget ≡ 声明量` 同源 ⇒ `ΣShare` 恒等于声明量 ⇒
        //     差值恒 0、本项**恒真**（真正拦下部分落定的是第 3 项）。生成侧改取**甲式**
        //     `closureTarget = Q − U` 后，`ΣShare` 变为 `Q − U`（≤ Q）；若本项仍比 `Q`，
        //     则**每个部分落定的 Allocation 都会误报失败** ⇒ 必须同步改为三量等式。
        //
        //   【为什么不是改成单侧不等式 `ΣShare ≤ ΣQ`】那会把「未排量漏记」放过：
        //     U 漏记 ⇒ `ΣShare + ΣU < ΣQ` 仍满足 `≤` ⇒ 硬校验被做空。
        //     2号位《N8-02口径确认》§三.2 亦明令「本判据**不得**改成单侧不等式」。
        //
        //   【鉴别力到哪一步 —— 不要夸大】本项与生成侧取**同一个 U 来源**（`Compress` 组装后经参数传入），
        //     故**端到端**的恒等式 `ΣShare + ΣU == ΣQ` 是设计使然、**不构成证明**。本项真正拦得住的是：
        //       (a) **外部传入不一致的 U** —— 反证：份额不变、只抽掉 U ⇒ 必红
        //           （`DemandCompletionSolverExitTests.Solver出口_部分净量_未排量漏记时_第1项三量等式必须红`）；
        //       (b) `DraftId` **键域错配**（归属不到 Allocation ⇒ 下方 `unattributedUnscheduledKeys` 直接失败）。
        //     ⚠ 生成侧「份额被放大」的**真鉴别器是第 3 项**（下方 `totalTaskShare > task.Quantity + 0.001m`）：
        //       U 漏记 ⇒ `closureTarget` 偏高 ⇒ 分摊比 > 1 ⇒ `ΣShare > Task.Quantity`。
        //       别把本项写成「唯一的真闸」（那会把鉴别力夸大）。
        var allocationTotalNetOutput = request.LogicalProductionDemands
            .GroupBy(d => d.AllocationSequence)
            .ToDictionary(g => g.Key, g => g.Sum(d => d.NetOutputQty));

        var sharesByAllocation = allocationShares
            .GroupBy(s => s.AllocationSequence)
            .ToDictionary(g => g.Key, g => g.ToList());

        // 未排量 U 按 `LogicalDemandKey`（= `UnscheduledTaskResult.DraftId` 的值域）归集到 Allocation。
        //   归属不到的 U **不静默丢弃**：键域错配若被吞掉，三量对账会退化成二量（与 2号位 §三.2 同口径）。
        var allocationSeqByDemandKey = request.LogicalProductionDemands
            .GroupBy(d => d.LogicalDemandKey, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().AllocationSequence, StringComparer.Ordinal);

        var unscheduledQtyByAllocation = new Dictionary<long, decimal>();
        var unattributedUnscheduledKeys = new List<string>();
        foreach (var unscheduled in unscheduledTasks)
        {
            if (unscheduled.UnscheduledQty <= 0m)
            {
                continue;
            }

            if (!allocationSeqByDemandKey.TryGetValue(unscheduled.DraftId, out var unscheduledAllocSeq))
            {
                unattributedUnscheduledKeys.Add(unscheduled.DraftId);
                continue;
            }

            unscheduledQtyByAllocation[unscheduledAllocSeq] =
                unscheduledQtyByAllocation.GetValueOrDefault(unscheduledAllocSeq) + unscheduled.UnscheduledQty;
        }

        if (unattributedUnscheduledKeys.Count > 0)
        {
            return new ValidationResult
            {
                IsValid = false,
                ErrorMessage = "未排量无法归属到Allocation（DraftId 值域应为 LogicalDemandKey）："
                    + string.Join("; ", unattributedUnscheduledKeys.Distinct(StringComparer.Ordinal).Take(5))
            };
        }

        // ── 2026-10-08 复审 NEW-P0-01 整改（**部分保留**，2026-10-17 N8-02 改口径）──
        //   「含未排定需求的 Allocation **不得静默跳过**本项闭合」这条**继续有效**（§二.4 明列禁止项）：
        //   本项**无条件**对所有**已产出份额**的 Allocation 执行。
        //   注：整条 Allocation 的所有需求都未排定时，它不产出任何 Task ⇒ 不产生份额行 ⇒ 不出现在
        //   `sharesByAllocation` ⇒ 本项**天然不适用**（这不是跳过，而是「无份额可闭合」）⇒ 「产能不足 ⇒
        //   Success=true + Unscheduled」的冻结口径（v1.7 §41）**不受影响**。
        //   ⚠ 改口径的部分：判据由 `ΣShare == ΣQ` 改为 `ΣShare + ΣU == ΣQ`
        //     ⇒ 「**部分**落定」由「判失败」变为「**合法通过**」（`ΣShare = S`、`ΣU = Q − S`）。
        foreach (var allocKvp in sharesByAllocation)
        {
            var allocationSeq = allocKvp.Key;
            var shares = allocKvp.Value;

            if (!allocationTotalNetOutput.TryGetValue(allocationSeq, out var expectedQty))
            {
                // 该 Allocation 无 Demand 定义（异常数据），跳过闭合校验
                continue;
            }

            decimal totalShare = shares.Sum(s => s.ComponentQty);
            var unscheduledQty = unscheduledQtyByAllocation.GetValueOrDefault(allocationSeq);
            var settledPlusUnscheduled = totalShare + unscheduledQty;
            if (Math.Abs(settledPlusUnscheduled - expectedQty) > 0.001m)
            {
                return new ValidationResult
                {
                    IsValid = false,
                    ErrorMessage = $"Allocation {allocationSeq} 数量闭合失败: "
                        + $"ΣShareQty+ΣUnscheduledQty={settledPlusUnscheduled}"
                        + $"（ΣShareQty={totalShare} + ΣUnscheduledQty={unscheduledQty}）"
                        + $", 期望NetOutputQty={expectedQty}"
                };
            }

            // 2. 验证每个ShareQty > 0
            foreach (var share in shares)
            {
                if (share.ComponentQty <= 0)
                {
                    // 2026-10-28（run36 实跑 `ShareQty <= 0: -0.4780` 定位需要）：判据与阈值**一字未动**，
                    //   只在报文尾部补出该 **Allocation 的上下文**——旧报文只有 Task 号与数值，
                    //   看不出是「哪条算路出的负份额、该 Allocation 一共多少条、声明量多少」，
                    //   下次再出同型只能重跑一遍。前缀 `Task … 的 ShareQty <= 0: …` 保持原样。
                    return new ValidationResult
                    {
                        IsValid = false,
                        ErrorMessage = $"Task {share.FinalDraftId} 的 ShareQty <= 0: {share.ComponentQty}"
                            + $"（AllocationSequence={allocationSeq}, 该Allocation份额条数={shares.Count}"
                            + $", ΣShareQty={totalShare}, 期望NetOutputQty={expectedQty}"
                            + $", ΣUnscheduledQty={unscheduledQty}）"
                    };
                }
            }
        }

        // 3. 验证每个FinalTask的ΣShare不超过Task.Quantity
        var sharesByTask = allocationShares
            .GroupBy(s => s.FinalDraftId)
            .ToDictionary(g => g.Key, g => g.Sum(s => s.ComponentQty));

        foreach (var task in tasks)
        {
            using var _tShare = Phase5ValidateProfiler.Enter("ShareLeQty");
            if (sharesByTask.TryGetValue(task.FinalDraftId, out var totalTaskShare))
            {
                if (totalTaskShare > task.Quantity + 0.001m)
                {
                    // ── 2026-10-22 诊断增强（2号位《PI法定量门禁适用对象与硬失败明细出口 v1.1》§一.3 请求1/2）──
                    //   **判据、容差 `+0.001m`、失败语义一律不动**（0号位 红线「Phase5 硬校验不得删」），
                    //   只把「为什么超」算出来写进错误文本（契约无改动、业务结果无改动）。
                    //
                    //   本项超限只有两种成因，二者可由下面的「缺口」一项**互斥判定**：
                    //     ① **Task 构成 > Quantity** —— merge 血缘之和超过 `task.Quantity`
                    //        （合并时数量与血缘不同步）⇒ 看「构成」段的 Σ血缘 与 锚点残余；
                    //     ② **闭合目标 > 末端构成合计** —— `Q − U` 比真实落定构成还高（U 漏记），
                    //        末位补差（`GenerateAllocationShares` 的「最后一个 Task」分支）把缺口整块
                    //        压到排序末位的那一个 Task 上 ⇒ 看「缺口」是否 ≠ 0。
                    //        （既有注释：本项才是「份额被放大」的真鉴别器 —— 见 `ValidateHardResult` 第 1 项注释。）
                    //   ⚠ 量级 0.001 级的舍入漂移是**另一条**（多个 Allocation 的 `Math.Round(…,3)` 累加），
                    //     与本例 2.5 vs 5.0 的结构量差不在一个量级，不要混为一谈。
                    var diag = new System.Text.StringBuilder();
                    diag.Append($"TaskShare数量不闭合: Task {task.FinalDraftId} 的 ΣShare={totalTaskShare} 超过 Quantity={task.Quantity}");

                    // (a) 该 Task 的构成 = merge 血缘 + 锚点残余（`GetTaskDemandComposition` 同源算法）
                    mergeLineage.TryGetValue(task.FinalDraftId, out var diagLineage);
                    var diagLineageTotal = diagLineage is null ? 0m : diagLineage.Sum(l => l.ShareQty);
                    diag.Append("; 构成: 血缘=");
                    diag.Append(diagLineage is null || diagLineage.Count == 0
                        ? "[]"
                        : "[" + string.Join(", ", diagLineage.Select(l => $"{l.DemandKey}:{l.ShareQty}")) + "]");
                    diag.Append($"(Σ血缘={diagLineageTotal}), 锚点残余=max(Quantity-Σ血缘,0)={Math.Max(task.Quantity - diagLineageTotal, 0m)}");

                    // (b) 该 Task 所挂每个 Allocation 的「闭合目标 Q−U」 vs 「末端构成合计」
                    var diagContributionByAlloc = new Dictionary<long, decimal>();
                    foreach (var diagContribution in BuildTerminalContributions(tasks, request, constraints, mergeLineage))
                    {
                        diagContributionByAlloc[diagContribution.AllocationSequence] =
                            diagContributionByAlloc.GetValueOrDefault(diagContribution.AllocationSequence) + diagContribution.Qty;
                    }

                    foreach (var diagAllocSeq in allocationShares
                                 .Where(s => s.FinalDraftId == task.FinalDraftId)
                                 .Select(s => s.AllocationSequence)
                                 .Distinct())
                    {
                        var diagQ = allocationTotalNetOutput.GetValueOrDefault(diagAllocSeq);
                        var diagU = unscheduledQtyByAllocation.GetValueOrDefault(diagAllocSeq);
                        var diagClosureTarget = Math.Max(diagQ - diagU, 0m);
                        var diagAllocContribution = diagContributionByAlloc.GetValueOrDefault(diagAllocSeq);
                        diag.Append($"; Allocation {diagAllocSeq}: 闭合目标Q-U={diagClosureTarget}(Q={diagQ},U={diagU})"
                            + $", 末端构成合计={diagAllocContribution}, 缺口={diagClosureTarget - diagAllocContribution}");
                    }

                    // ── 2号位 v1.1 §四.2 「熔断前内部已排 Task 数」出口 —— **不扩契约** ──
                    //   `ConstraintContext.TraceNotes` 已在**失败态**经 `DomainSolveResult.SolveTraceNotes`
                    //   导出（失败态出口的 `SolveTraceNotes = constraints.TraceNotes`；载体 2号位 已落地），2号位 原样落库即可，
                    //   无需在 `DomainSolveResult` 新增成员。两个 ReasonCode 均为**新增**值，不与既有码冲突
                    //   （既有码取值见 `PhaseOneConstraintBuilder` 的 SCOPE_REFERENCE_MISSING 等）。
                    constraints.TraceNotes.Add(new SolveTraceNote
                    {
                        Key = task.FinalDraftId,
                        ReasonCode = "PHASE5_TASKSHARE_OVER_QUANTITY",
                        Message = diag.ToString(),
                        Level = "Error"
                    });
                    constraints.TraceNotes.Add(new SolveTraceNote
                    {
                        Key = string.Empty,
                        ReasonCode = "PHASE5_BREACH_SCOPE",
                        Message = $"熔断前内部已排 Task 数={tasks.Count}；触发 Task={task.FinalDraftId}；"
                            + $"ΣShare={totalTaskShare}；Quantity={task.Quantity}",
                        Level = "Error"
                    });

                    return new ValidationResult
                    {
                        IsValid = false,
                        // 2026-10-16（2号位 §1.4 ②）：诊断名沿用**冻结词**「TaskShare数量不闭合」——
                        //   逐字出处：`03 v2.0 §41:1106`「TaskShare数量不闭合；」／`Pegging v1.6 §17.4:759`
                        //   （与 §17.4 硬错误清单的「TaskShare与Allocation不闭合」同源）。数值明细保留以便定位。
                        ErrorMessage = diag.ToString()
                    };
                }
            }
        }

        // 4. 验证FinalTask Resource硬互斥（同一资源上的时间段不重叠）
        // 非资源工序 Task（ResourceId=NULL）不占资源 → 不参与资源互斥校验（0号位 2026-09-22 裁决）
        // ── 2026-11-09（应 2号位 Run 999423 `FAMILY_JS` 整域 0 产出）：**空占用窗不得参与互斥校验** ──
        //   零时长任务（`EffProcMin=0` 且 `SetupMin=0`）的占用窗是 `[t, t)` —— **空集**，
        //   按半开区间定义不与任何窗相交，语义上也不消耗资源。
        //   但 2026-10-27 那次只修了「空窗落在别人起点/终点」的情形（那时 `a.End > b.Start` 或
        //   `a.Start < b.End` 恰好为假）；**空窗落在别人窗口内部**时两个不等号同时成立 ⇒ 仍被误判冲突。
        //   实测反例（`FAMILY_JS`，2027-02-11 16:15:25）：
        //     A `ca3c097f` [2027-02-09 12:34:28 - 2027-02-12 09:38:49]（EffProcMin=1444.36）
        //     B `ec86af23` [2027-02-11 16:15:25 - 2027-02-11 16:15:25]（EffProcMin=0）
        //   —— B 是空窗，落在 A 的内部，被判「重叠」⇒ 整个域 `Success=false`、0 产出。
        //   **这不是放宽硬校验**：真实重叠仍是两个非空窗，过滤条件对它们恒真，判据一字未动。
        var tasksByResource = tasks
            .Where(t => t.ResourceId is not null)
            .GroupBy(t => t.ResourceId!.Value)
            .ToDictionary(
                g => g.Key,
                g => g
                    .Where(t => t.PlannedStartTime.AddMinutes(-(double)t.SetupTime) < t.PlannedEndTime)
                    .OrderBy(t => t.PlannedStartTime)
                    .ToList());

        foreach (var resourceGroup in tasksByResource.Values)
        {
            for (int i = 0; i < resourceGroup.Count - 1; i++)
            {
                var current = resourceGroup[i];
                var next = resourceGroup[i + 1];

                // 当前Task的结束时间（包括Setup）必须 <= 下一个Task的开始时间（Setup之前）
                var currentOccupancyStart = current.PlannedStartTime.AddMinutes(-(double)current.SetupTime);
                var nextOccupancyStart = next.PlannedStartTime.AddMinutes(-(double)next.SetupTime);

                // ── 2026-10-27 修复：改为与调度侧 `PhaseTwoInitialScheduler.Overlaps` **逐字相同**的
                //   **半开区间**判据 `a.Start < b.End && a.End > b.Start`。
                //
                //   原判据只有半边 `current.PlannedEndTime > nextOccupancyStart`（漏了
                //   `next.PlannedEndTime > currentOccupancyStart`）⇒ 对**零时长占用窗** `[t, t)` 判错：
                //   · 调度侧按半开区间认为空区间不与任何窗重叠 ⇒ 允许把它放在别的任务的起点上；
                //   · Phase5 只比「我的结束 > 你的开始」⇒ 判成重叠 ⇒ **合法排程被判 Domain 失败**。
                //   PV190 实跑（2026-10-27 整程档）实测反例：
                //     `Resource 13394: Task 3623e9b8 [09:05:13-09:35:55] 与 Task 4c3ded1f [09:05:13-09:05:13] 重叠`
                //     —— 后者是**零时长**（09:05:13-09:05:13），空区间，实际不占资源。
                //   ⚠ 这不只是零时长的问题：半边判据的结论**还取决于同起点两个任务的排序先后**
                //     （`OrderBy(t => t.PlannedStartTime)` 稳定排序 ⇒ 同起点时谁在前由原表次序决定），
                //     同一个排程可能一次判失败、一次判通过 —— 不可重放。
                //
                //   **这不是放宽硬校验**：`Overlaps` 是调度侧判定「能不能放」的那同一个定义，
                //   本项原本要守的「同资源不得同时被两个任务占用」**一字未松**；
                //   真正重叠（`09:05-09:35` 与 `09:10-09:20`）仍然被下面的 `&&` 拦下。
                // ── 2026-10-31（应 2号位《FAMILY_X 整域求解失败》§9.1／§9.2）：**只改诊断输出，判据一字未动** ──
                //   ① 时间戳必须带日期。原来只有 `HH:mm:ss`，`16:59:56 → 15:47:06` 只能确定
                //      「终点晚于起点 ⇒ 不同日」，**差一天还是差三天看不出来**
                //      （差一天 = 22h47m10s，差三天 = 70h47m10s）—— 那次定位就卡在这个不可判上。
                //   ② 失败只抛一行，且 A 路会把整份 FinalTask 清空（Task 表零行）⇒ 事后无任何反查依据，
                //      只能靠反推。这里把两个涉事任务的属性直接写进消息，不必重跑。
                if (currentOccupancyStart < next.PlannedEndTime
                    && current.PlannedEndTime > nextOccupancyStart)
                {
                    return new ValidationResult
                    {
                        IsValid = false,
                        ErrorMessage =
                            $"Resource {current.ResourceId} 时间冲突: "
                            + $"Task {current.FinalDraftId} [{currentOccupancyStart:yyyy-MM-dd HH:mm:ss}-{current.PlannedEndTime:yyyy-MM-dd HH:mm:ss}] "
                            + $"与 Task {next.FinalDraftId} [{nextOccupancyStart:yyyy-MM-dd HH:mm:ss}-{next.PlannedEndTime:yyyy-MM-dd HH:mm:ss}] 重叠"
                            + $" | A[{DescribeConflictTask(current, allocationSeqByDemandKey)}]"
                            + $" | B[{DescribeConflictTask(next, allocationSeqByDemandKey)}]"
                    };
                }
            }
        }

        // 5. 验证Task不早于Material AvailableTime
        // 第5轮修复：必须按累计数量达到Task所需Qty，取真正Material Ready Time
        //
        // ── 2026-10-27 修复：所需数量必须与**调度侧**同一口径（**逐需求 `NetOutputQty`**），
        //   不得取 `task.PlannedProcessQty`。
        //
        //   原实现 `requiredQty = task.PlannedProcessQty` 对**合批 Task** 恒为假失败：
        //     · 合批后 `PlannedProcessQty = mergedQty`（**两个需求之和**）
        //       —— `PhaseTwoInitialScheduler.cs:8582`，而 `SourceDraftId` 仍是**锚需求**
        //       （`:8571` `SourceDraftId = targetTask.SourceDraftId`）；
        //     · 而 `MaterialAvailability` 是**按 `AllocationSequence`（分配批）分组**的
        //       （`PhaseOneConstraintBuilder.BuildMaterialAvailability:1249-1266`），
        //       一组只覆盖**本分配批内需求**的量；
        //     · ⇒ 拿「合并后总量」去凑「单个分配批的量」**永远凑不满** ⇒ 落进
        //       「物料始终不足」分支 ⇒ 取**最后一段**的到货时间 ⇒ 一个**调度侧认为合法**的
        //       合批 Task 被判「早于物料可用」⇒ 整域失败。
        //
        //   现改为：按 `GetTaskDemandComposition`（含 merge 血缘，与第 8 项同源）取该 Task 的
        //   **真实需求构成**，**逐个构成需求**用**它自己的 `NetOutputQty`** 算物料可用时间 ——
        //   这正是调度侧的口径：
        //     `GetMaterialEarliestTime(demand.AllocationSequence, demand.NetOutputQty, …)`
        //     （`PhaseTwoInitialScheduler.cs:3670` 倒排、`:3903` 正排；`PhaseFourLocalRepair.cs:1363` 同式）。
        //
        //   **不是放宽/绕过**：合批的**每一个**构成需求都被逐个检查（原实现只看锚需求那一个
        //   AllocationSequence，别的构成需求根本没查）；且 `requiredQty` 从「合计」降到「单需求」
        //   ⇒ 算出的可用时间只会**更早或相同**，判据单调不更严，也不会松掉真实违规 ——
        //   真实「物料不够就开工」在调度侧已由 `isSufficient=false` 走 `MATERIAL_INSUFFICIENT`
        //   出口报出（本项只兜底「时间早于物料」）。
        var demandByKeyForMaterial = request.LogicalProductionDemands
            .GroupBy(d => d.LogicalDemandKey)
            .ToDictionary(g => g.Key, g => g.First());

        // ── 0号位 v1.5（2026-11-19）：时间未定切片的时点改由「已排 Task 推导」 ──
        //   子件需求的最晚 `PlannedEndTime` + 跨物料 Lag = 父件可用的任务推导下界。
        //   下界不可得（无子件边 / 子件未排）⇒ 该切片**时间不可判**：不得据此删 Task，
        //   也不得把计划期末上界当可用（调度侧 Phase2 已按同一规则处理）。
        var maxEndByDemandForMaterial = tasks
            .GroupBy(t => t.SourceDraftId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Max(t => t.PlannedEndTime), StringComparer.Ordinal);

        DateTime TaskDerivedFloor(string demandKey)
        {
            if (!constraints.CrossMaterialParentToChildren.TryGetValue(demandKey, out var children)
                || children.Count == 0)
            {
                return DateTime.MinValue;
            }
            var floor = DateTime.MinValue;
            foreach (var childKey in children)
            {
                if (!maxEndByDemandForMaterial.TryGetValue(childKey, out var childEnd)) continue;
                if (constraints.CrossMaterialLagMinutes.TryGetValue((demandKey, childKey), out var lagMinutes))
                    childEnd = childEnd.AddMinutes((double)lagMinutes);
                if (childEnd > floor) floor = childEnd;
            }
            return floor;
        }

        foreach (var task in tasks)
        {
            using var _tMat = Phase5ValidateProfiler.Enter("MaterialTiming");
            foreach (var (compositionDemand, compositionQty) in GetTaskDemandComposition(task, demandByKeyForMaterial, mergeLineage, constraints.RawBatchNetByExecutionBatchKey, execQtyByBatchOpForClosure, constraints))
            {
                if (!constraints.MaterialAvailability.TryGetValue(compositionDemand.AllocationSequence, out var segments)
                    || segments.Count == 0)
                {
                    continue;
                }

                // 按时间排序Segments，累计数量直到满足Task需求
                var sortedSegments = segments.OrderBy(s => s.AvailableTime).ToList();
                decimal cumulativeQty = 0m;
                DateTime? materialReadyTime = null;

                // ── 该**构成需求**所需的物料数量 = 本 Task 对该需求占的**份额**，**不是**需求整单 NetOutputQty ──
                //   `GetTaskDemandComposition` 的元组第二元就是份额（锚点 = task.Quantity − Σ合批血缘；合批成员 = 各自 ShareQty）。
                //   旧实现丢弃份额、改用 `compositionDemand.NetOutputQty`（整单）⇒ 拆批/合批时每一条子 Task 都被要求
                //   「物料累计凑满整单」才许开工 ⇒ 与调度侧（按该批份额查物料）口径不一致 ⇒ 物料稍不足整单即误判「早于物料」、
                //   整域清空。整单不拆时二者相等（份额 == NetOutputQty）⇒ 本修正对未拆/未合批需求**零行为变化**。
                var requiredQty = compositionQty;
                var floorForUnknownTime = TaskDerivedFloor(compositionDemand.LogicalDemandKey);
                var unknownTimeUnjudgeable = false;

                foreach (var segment in sortedSegments)
                {
                    cumulativeQty += segment.Quantity;
                    if (cumulativeQty >= requiredQty)
                    {
                        if (segment.NeedsTaskDerivedTime)
                        {
                            // 时点必须由已排 Task 推导（时间未定 / `SH_LINKED` 占位）
                            if (floorForUnknownTime > DateTime.MinValue)
                            {
                                materialReadyTime = floorForUnknownTime;
                            }
                            else if (segment.IsTimeUnknown)
                            {
                                // 时间未定且无下界 ⇒ 时间不可判（不据此删 Task）
                                unknownTimeUnjudgeable = true;
                            }
                            else
                            {
                                // `SH_LINKED` 却拿不到硬边下界 ⇒ **契约缺失**：不得把 planningStart 占位当可用
                                //   （0号位 v1.5 §三 1-CF-B.4「硬边故意缺失时不得悄悄当即期可用」）
                                materialReadyTime = DateTime.MaxValue;
                            }
                        }
                        else
                        {
                            materialReadyTime = segment.AvailableTime;
                        }
                        break;
                    }
                }

                // 如果累计数量仍不足，取最后一个Segment的时间（物料始终不足）
                //   ⚠ 时间未定且无下界时**不判**（否则会把"时间未定"误当"缺料"删 Task）
                if (materialReadyTime == null && !unknownTimeUnjudgeable && sortedSegments.Count > 0)
                {
                    materialReadyTime = sortedSegments.Last().AvailableTime;
                }

                if (materialReadyTime.HasValue && task.PlannedStartTime < materialReadyTime.Value)
                {
                    // ── 冻结 v1.42/v2.7「缺料→阻断该需求、其它独立 Task 继续」＋ v1.7 §41「物料不足=Success+未排」──
                    //   不再「整域废」：标记该 Task 整条剔除；未排 U 的数量在下方统一按「被删 share 的
                    //   ComponentQty」算（与删除的份额严格对平，见级联块注释）。
                    materialInsufficientTaskIds.Add(task.FinalDraftId);
                    break;   // 本 Task 已判不足，跳出其构成循环，继续下一个 Task
                }
            }
        }

        // ── check #5 把「物料不足」的 Task 整条剔除 + 对应份额剔除，其余 Task 继续参与后续 #6/#7/#8 校验 ──
        //   2026-11-18（FAMILY_CYL 离线重放 UPMISS 定位）：原实现只删「本 Task」，但 `taskDependencies`
        //   是在删 Task **之前**（行 96 GenerateTaskDependencies）生成的 —— 删掉某上游后，其下游的依赖边
        //   悬空指向不存在的上游 ⇒ 第 7 项判 `UPMISS`（离线重放实测：up=d635e603 被删、down=15cf937b 悬空）。
        //   修法两层：
        //     ① **沿依赖边向下游级联剔除**——上游产不出 ⇒ 其所有下游也产不出（与「阻断该需求、其它独立继续」一致）；
        //     ② 依赖边只保留**两端都在场**的，删掉一切碰到被删 Task 的边（真·损坏的边——两端本就不存在——
        //        不受此影响，仍由 #7 判 UPMISS/DOWNMISS 拦下）。
        if (materialInsufficientTaskIds.Count > 0)
        {
            var removed = new HashSet<string>(materialInsufficientTaskIds, StringComparer.Ordinal);
            bool grew = true;
            while (grew)
            {
                grew = false;
                foreach (var dep in taskDependencies)
                {
                    if (removed.Contains(dep.UpstreamFinalDraftId) && removed.Add(dep.DownstreamFinalDraftId))
                    {
                        grew = true;
                    }
                }
            }

            // ── 2026-11-19（逐条明细定位）：缺料剔除后，对**每个受影响的 AllocationSequence** 做 U 对账 ──
            //   原实现按 cq / 按被删 share 的 SourceDraftId 归 U，遇合批/多切片归属错 ⇒ 一个 Net=20 的需求
            //   记出 U=30（把别人的份额算它头上）、无 share 的需求又整条漏报（实测 seq=258628 U=30；
            //   seq=654493 Net=20 却 0 share 0 U）。
            //   修法（**数学保证闭合**）：对每个受影响 seq，
            //     material U = Net(seq) − Σ存活Share(seq) − Σ已报U(seq)  （残余缺口；>0 才补）
            //   ⇒ 该 seq 的 ΣShare + ΣU(已报U+material) == Net 恒成立；无 share 的也补得上。
            var taskSourceById = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var t in tasks)
            {
                if (!string.IsNullOrEmpty(t.FinalDraftId) && !string.IsNullOrEmpty(t.SourceDraftId))
                    taskSourceById[t.FinalDraftId] = t.SourceDraftId;
            }
            // 被删 Task 的所属需求 → 记入「缺料剔除需求集合」（供三层闭合判未排定，与 U 数量解耦）。
            foreach (var tid in removed)
            {
                if (taskSourceById.TryGetValue(tid, out var removedDk) && !string.IsNullOrEmpty(removedDk))
                    materialRemovedDemandKeys.Add(removedDk);
            }

            // 受影响 seq：被删 share 的 seq ∪ 被删 Task 所属需求的 seq。
            var affectedSeq = new HashSet<long>();
            foreach (var s in allocationShares)
            {
                if (removed.Contains(s.FinalDraftId)) affectedSeq.Add(s.AllocationSequence);
            }
            foreach (var tid in removed)
            {
                if (taskSourceById.TryGetValue(tid, out var dk2)
                    && demandByKeyForMaterial.TryGetValue(dk2, out var dm2))
                {
                    affectedSeq.Add(dm2.AllocationSequence);
                }
            }

            // §2.3 三路径一致：缺料剔除同样须先证四账可安全对称扣回，再删 Task/份额；
            //   证不了（来源明细缺键 / 扣后剩余为负）⇒ 真实全局错账，保持 FAILED，不借 Remove/clamp 吞账。
            if (!CanSafelyRevokeSharedSupply(constraints, materialRemovedDemandKeys))
            {
                return new ValidationResult
                {
                    IsValid = false,
                    ErrorMessage = "K06_SHARED_SUPPLY_REVOKE_UNSAFE|parents="
                        + string.Join(",", materialRemovedDemandKeys)
                        + " 缺料剔除须对称扣回四账，但待撤来源明细缺键或扣后剩余为负 ⇒ 真实错账，"
                        + "不得借 Remove/clamp 吞账；保持 FAILED（0号位裁决 v1.2 §2.3）。"
                };
            }

            tasks.RemoveAll(t => removed.Contains(t.FinalDraftId));
            allocationShares.RemoveAll(s => removed.Contains(s.FinalDraftId));
            taskDependencies.RemoveAll(d =>
                removed.Contains(d.UpstreamFinalDraftId) || removed.Contains(d.DownstreamFinalDraftId));

            // ── 2026-12-16（0号位 补丁说明「若 P5 删改任务未同步相关四账」）──────────────
            //   实证：本剔除路径原先只删 Task/Share/Dependency，**四本共享供给账未同步**
            //   ⇒ 被剔 Task 原占的供给仍记「已消费」，后续需求按虚高已消费判可用量。
            //   此处按被剔需求（父件）对称扣回四账；只动这些父件自己的份额，不动他父。
            //   ⚠ 不改判定、不放松校验；仅补齐既有事务的写集同步。
            if (materialRemovedDemandKeys.Count > 0)
            {
                RevokeSharedSupplyForParents(constraints, materialRemovedDemandKeys);
                // v1.9 §6.2：PI 累计账同事务扣回（只扣被剔需求自己那几笔）。
                RevokePiStageCommitForParents(piLedgerSource, constraints, materialRemovedDemandKeys, tasks);
            }

            if (affectedSeq.Count > 0)
            {
                var netBySeq = request.LogicalProductionDemands
                    .GroupBy(d => d.AllocationSequence).ToDictionary(g => g.Key, g => g.Sum(d => d.NetOutputQty));
                var surviveShareBySeq = allocationShares
                    .GroupBy(s => s.AllocationSequence).ToDictionary(g => g.Key, g => g.Sum(s => s.ComponentQty));
                var keyToSeq = request.LogicalProductionDemands
                    .Where(d => d.LogicalDemandKey is not null)
                    .GroupBy(d => d.LogicalDemandKey!, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.First().AllocationSequence, StringComparer.Ordinal);
                var reportedUBySeq = new Dictionary<long, decimal>();
                foreach (var u in unscheduledTasks)
                {
                    if (u.UnscheduledQty <= 0m) continue;
                    if (keyToSeq.TryGetValue(u.DraftId, out var sq))
                        reportedUBySeq[sq] = reportedUBySeq.GetValueOrDefault(sq) + u.UnscheduledQty;
                }
                var repKeyBySeq = request.LogicalProductionDemands
                    .Where(d => d.LogicalDemandKey is not null)
                    .GroupBy(d => d.AllocationSequence).ToDictionary(g => g.Key, g => g.First().LogicalDemandKey!);

                foreach (var seq in affectedSeq)
                {
                    if (!netBySeq.TryGetValue(seq, out var net)) continue;
                    var survShare = surviveShareBySeq.GetValueOrDefault(seq);
                    var reportedU = reportedUBySeq.GetValueOrDefault(seq);
                    var needed = net - survShare - reportedU;
                    if (needed <= 0.001m) continue;
                    if (!repKeyBySeq.TryGetValue(seq, out var repKey) || string.IsNullOrEmpty(repKey)) continue;
                    materialInsufficientUnscheduled.Add(new UnscheduledTaskResult
                    {
                        DraftId = repKey,
                        Reason = "PHASE5_MATERIAL_INSUFFICIENT",
                        UnscheduledQty = needed,
                    });
                }
            }
        }

        // 6. 验证Locked Anchor是否保持原地
        foreach (var lockedTask in constraints.LockedTasks.Values)
        {
            var correspondingTask = tasks
                .FirstOrDefault(t => t.SourceDraftId == lockedTask.DraftId &&
                                    t.ResourceId == lockedTask.ResourceId);

            if (correspondingTask != null)
            {
                // 验证时间是否与锁定时间一致
                if (Math.Abs((correspondingTask.PlannedStartTime - lockedTask.LockedStart).TotalSeconds) > 1 ||
                    Math.Abs((correspondingTask.PlannedEndTime - lockedTask.LockedEnd).TotalSeconds) > 1)
                {
                    return new ValidationResult
                    {
                        IsValid = false,
                        ErrorMessage = $"Locked Task {lockedTask.DraftId} 时间未保持原地: 期望[{lockedTask.LockedStart:HH:mm:ss}-{lockedTask.LockedEnd:HH:mm:ss}], 实际[{correspondingTask.PlannedStartTime:HH:mm:ss}-{correspondingTask.PlannedEndTime:HH:mm:ss}]"
                    };
                }
            }
        }

        // 7. 第5轮修复：验证TaskDependency硬约束
        //   2026-10-28：判据体抽到 `CheckTaskDependencies` —— 一份实现两处用：
        //     ① 本条（生产硬校验）；② `CheckTaskDependenciesForTest`（Phase5 快照重放，见
        //     `LPS.APS.Tests/Unit/PhaseFiveReplayTests.cs`）。抽出后判据/文本/顺序一字未改。
        // 0号位 v2.16 §3：最终硬校验与 P2/P4/P5 同一「必要量阈值 + 适用 LT」口径。
        // ── 0号位 v2.24 §2.2（2026-12-08）：必要量从 **ATS（合法已落批的原始需求份额）** 独立推导 ──
        //   台账已提交量只说明「账上记了多少」，不能反过来定义「应该要多少」。
        //   序列号撞键（同 AllocationSequence 多个需求）时不猜，跳过该序列（保守：不放大必要量）。
        var landedOriginalShareByDemand = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var demandKeyByAllocationSequence = new Dictionary<long, string>();
        var ambiguousAllocationSequences = new HashSet<long>();
        foreach (var lpd in request.LogicalProductionDemands)
        {
            if (lpd?.LogicalDemandKey is not string lpdKey) continue;
            if (demandKeyByAllocationSequence.TryGetValue(lpd.AllocationSequence, out var existingDemand)
                && !string.Equals(existingDemand, lpdKey, StringComparison.Ordinal))
            {
                ambiguousAllocationSequences.Add(lpd.AllocationSequence);
                continue;
            }
            demandKeyByAllocationSequence[lpd.AllocationSequence] = lpdKey;
        }
        foreach (var share in allocationShares)
        {
            if (ambiguousAllocationSequences.Contains(share.AllocationSequence)) continue;
            if (!demandKeyByAllocationSequence.TryGetValue(share.AllocationSequence, out var shareDemand)) continue;
            landedOriginalShareByDemand[shareDemand] =
                landedOriginalShareByDemand.GetValueOrDefault(shareDemand) + share.ComponentQty;
        }

        var ledgerReadyForValidation = ComputeLedgerReadyTimes(
            request, tasks, constraints, reportSupplyGaps: true, landedOriginalShareByDemand,
            out var knownInsufficientEdges, out _, out _, out var hardBlockedLedgerPairs);

        // ── 0号位 f7bf0904 共同版收口函 §2.1-B：K06 与 DEPORD 共用同一「被撤真实供给 → 父祖失供闭包」迭代 ──
        //   裁决原文：「复用当前已实现的局部闭包函数/迭代逻辑，不重新设计 Phase5。K06 与 DEPORD（及既有 check#5
        //   受影响范围）都按被撤真实供给、依赖、四账、合批血缘追溯受影响需求。每轮生成新的真实必要量、ready、
        //   hardBlocked、依赖、Task/ATS 与 Timing；复验使用本轮新值……不得仅删除边或重用旧时点。」
        //   本函数把原 K06 闭包迭代**逐字**抽出共用（K06 路径行为一字不变）：seed = 本次触发被撤的父件集合，
        //   reasonCode = 触发诊断（K06 缺料 / DEPORD 越序）。迭代内锁定/账安全守卫证不了 ⇒ Converged=false
        //   （调用方保持原 FAILED，不放松校验）；每轮重算必要量/ready/hardBlocked 并按真实失供扩父祖
        //   （有可证足量替代者保留），有界收敛。返回本轮重算后的边/ready/hardBlocked/落定量，
        //   供调用方以**本轮新值**复验（DEPORD 不再复用旧时点）。
        //   父祖失供扩闭包沿用 §2.1：只对「子件已被撤」的边扩，既有真实错账仍由 CheckUnprovableLedgerEdges 硬拒。
        HashSet<string> CollectViolatingParents(
            IReadOnlyList<(string Parent, string Child, decimal Required, decimal Available)> edges)
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            var byId = new Dictionary<string, FinalTaskDraft>(StringComparer.Ordinal);
            foreach (var t in tasks) byId[t.FinalDraftId] = t;
            foreach (var e in edges)
            {
                foreach (var dep in taskDependencies)
                {
                    if (!byId.TryGetValue(dep.DownstreamFinalDraftId, out var dn)) continue;
                    if (!byId.TryGetValue(dep.UpstreamFinalDraftId, out var up)) continue;
                    if (!string.Equals(dn.SourceDraftId, e.Parent, StringComparison.Ordinal)) continue;
                    if (!string.Equals(up.SourceDraftId, e.Child, StringComparison.Ordinal)) continue;
                    set.Add(e.Parent);
                }

                // 0号位 v1.9 H2「缺 TaskDependency 但有真实账」：依赖行缺失不等于未消费，
                //   按四账真实消费足迹补齐，否则依赖行缺失时撤不了、只能整域 FAILED。
                if (!set.Contains(e.Parent)
                    && constraints.SharedSupplyCommittedByEdge
                        .TryGetValue((e.Parent, e.Child), out var consumedEdge)
                    && consumedEdge > 0m)
                {
                    set.Add(e.Parent);
                }
            }
            return set;
        }

        (bool Converged,
         IReadOnlyList<(string Parent, string Child, decimal Required, decimal Available)> FinalEdges,
         IReadOnlyDictionary<(string Parent, string Child), DateTime> FinalReady,
         IReadOnlySet<(string Parent, string Child)> FinalHardBlockedPairs,
         IReadOnlyDictionary<string, decimal> FinalLandedShare)
        RunSupplyClosure(HashSet<string> seedToRevoke, string reasonCode)
        {
            // ── 0号位 f7bf0904 共同版收口函 §2.1-A：替代判据按**必要子件物料的真实来源**， ──
            //   不得用父件自身订单血缘总量（旧实现 Sum(G 自身 AllocationLineage.Quantity)≥净量 就保留 G，
            //   把 G 自身 NEW_REQUIREMENT/库存/晚到采购/别物料库存都当替代 —— 那不是所缺子件物料的供给）。
            //   裁决：「不要因为任何父件自己的库存/需求量就放过其生产 Task 的必需物料」。
            //   现复用真实必要边 + 子件来源时间线 + 四账：只有原承接范围内该必要子件供给实际合法、量足、
            //   时点满足（含适用 LT/交接）、未被其它消费者占用且本父来源归属可闭合，才保留 G；
            //   证不了 ⇒ false（失供 G 按真实 U 入闭包），方向保守、绝不把失供件误放。
            //   本父真实必要量按合法已落份额折算（与 TryComputeReadyTimesBySource 同源）；G 尚未被撤时其份额稳定。
            var landedRequiredByEdgeForClosure =
                BuildLandedRequiredByEdge(request, constraints, landedOriginalShareByDemand);
            bool HasProvablySufficientAlternative(string parentKey, string childKey)
            {
                // 边身份必须唯一可证（歧义/同父同子多边 ⇒ 不认替代，保守）。
                if (constraints.CrossMaterialEdgeAmbiguous.Contains((parentKey, childKey))) return false;
                if (!constraints.CrossMaterialEdges.TryGetValue((parentKey, childKey), out var edges)
                    || edges.Count != 1) return false;
                var edge = edges[0];
                if (edge.RequiredQty <= 0m) return true;   // 无数量约束 ⇒ 不构成失供

                // 必要子件 childKey 的**真实来源时间线**（库存/在途/存活产出）——复用同一份实现：
                //   NEW_REQUIREMENT、未知时点非库存已在 BuildTimeline 内剔除 ⇒ 父件自身订单血缘不在此列。
                var childLpd = request.LogicalProductionDemands
                    .FirstOrDefault(d => string.Equals(d.LogicalDemandKey, childKey, StringComparison.Ordinal));
                var childTasks = tasks
                    .Where(t => t is not null && string.Equals(t.SourceDraftId, childKey, StringComparison.Ordinal))
                    .ToList();
                var childLineage = childLpd?.DemandKey is string cdk
                    ? (request.AllocationLineage ?? Array.Empty<AllocationLineage>())
                        .Where(l => l?.DemandKey is string dk && string.Equals(dk, cdk, StringComparison.Ordinal))
                        .ToList()
                    : new List<AllocationLineage>();
                var timeline = SharedSupplyLedger.BuildTimelineForDemandCore(
                    request, childLpd, childTasks, childLineage, constraints);
                if (timeline.Count == 0) return false;   // 必要子件无任何真实供给 ⇒ 无替代

                // 本父真实必要量（按合法已落份额折算，与判定同源）。
                var landedRequired = landedRequiredByEdgeForClosure.TryGetValue((parentKey, childKey), out var lr) ? lr : 0m;
                var required = SharedSupplyLedger.RequiredQtyForEdge(edge.RequiredQty, landedRequired);

                // 本父在子件各来源的**真实足迹**（四账）：核来源存活/容量/归属闭合 + 量足 + 齐套时点。
                //   与主判定路径 TryComputeReadyTimesBySource 逐字同一份判据（TryComputeParentOwnReach）。
                var ledgerIndex = SharedSupplyLedger.SupplyLedgerIndex.Build(constraints);
                var byParentSource = ledgerIndex.ForChild(childKey);
                if (!TryComputeParentOwnReach(timeline, byParentSource, parentKey, required, 0.0001m,
                        out var reached, out _, out _)) return false;   // 来源失效/超容量 ⇒ 归属不闭合，不认替代
                if (reached is null) return false;   // 本父真实足迹凑不够必要量 ⇒ 失供，无替代

                // 时点满足（含适用 LT/交接）：齐套时点不得晚于本父实际消费（最早开始）时点。
                var readyAt = reached.Value.AddMinutes((double)edge.LagMinutes);
                var parentStart = tasks
                    .Where(t => string.Equals(t.SourceDraftId, parentKey, StringComparison.Ordinal))
                    .Select(t => (DateTime?)t.PlannedStartTime).Min();
                if (parentStart is null || readyAt > parentStart.Value) return false;   // 替代晚到 ⇒ 不认

                return true;
            }

            var revokedAll = new HashSet<string>(StringComparer.Ordinal);
            var closureGuardLimit = request.LogicalProductionDemands.Count + 1;
            var toRevoke = seedToRevoke;
            var currentEdges = new List<(string Parent, string Child, decimal Required, decimal Available)>();
            IReadOnlyDictionary<(string Parent, string Child), DateTime> finalReady =
                new Dictionary<(string Parent, string Child), DateTime>();
            IReadOnlySet<(string Parent, string Child)> finalHardBlocked =
                new HashSet<(string Parent, string Child)>();
            IReadOnlyDictionary<string, decimal> finalLanded =
                new Dictionary<string, decimal>(StringComparer.Ordinal);
            for (var closureIter = 0; closureIter < closureGuardLimit && toRevoke.Count > 0; closureIter++)
            {
                // 锁定保护：任一被撤候选命中锁定 Task ⇒ 不做局部撤销，保持 FAILED。
                var revokeTargets = tasks.Where(t => toRevoke.Contains(t.SourceDraftId)).ToList();
                // ── 0号位 f7bf0904 §2.2 合批锁边界：存活锚点/成员 Task 虽不在 toRevoke，但 ──
                //   ReduceSharedTaskForRevokedMembers 会按被撤成员份额**减量重建**它 —— 这也属「实际修改集合」。
                //   裁决「锁定物理批不改、不能因锚点不在撤销集合就减量锁定 Task、不静默改锁、不安全硬拒」：
                //   按 Reduce 同一条件（被撤份额>0 且减量后非负、原量>0 ⇒ 将重建）核锁，命中则保持 FAILED。
                //   （SplitMergedTasksForRevokedAnchors 改的是锚点 SourceDraftId∈toRevoke，已被 revokeTargets/toRevoke 覆盖。）
                var reduceWillRebuild = new List<FinalTaskDraft>();
                foreach (var kv in mergeLineage)
                {
                    var removedShare = kv.Value.Where(c => toRevoke.Contains(c.DemandKey)).Sum(c => c.ShareQty);
                    if (removedShare <= 0m) continue;
                    var mt = tasks.FirstOrDefault(t => string.Equals(t.FinalDraftId, kv.Key, StringComparison.Ordinal));
                    if (mt is null) continue;
                    if (mt.Quantity - removedShare >= 0m && mt.Quantity > 0m) reduceWillRebuild.Add(mt);
                }
                var hasLocked = revokeTargets.Any(t => t.ExecutionLockId is not null)
                                || toRevoke.Any(p => constraints.LockedTasks.Keys
                                    .Any(k => string.Equals(k.DraftId, p, StringComparison.Ordinal)))
                                || reduceWillRebuild.Any(t => t.ExecutionLockId is not null
                                    || constraints.LockedTasks.Keys
                                        .Any(k => string.Equals(k.DraftId, t.SourceDraftId, StringComparison.Ordinal)));
                if (hasLocked)
                {
                    return (false, currentEdges, finalReady, finalHardBlocked, finalLanded);
                }

                // §2.3：扣账安全预检必须在删 Task/份额**之前**——来源明细缺键/扣后剩余为负 ⇒ 错账，
                //   无法安全撤销 ⇒ 保持 FAILED，不得借 Remove/clamp 吞错账（裁决 v1.2 §2.3）。
                if (!CanSafelyRevokeSharedSupply(constraints, toRevoke))
                {
                    return (false, currentEdges, finalReady, finalHardBlocked, finalLanded);
                }

                // §2.3 Case A：锚点被撤但合批 Task 有合法存活成员 ⇒ 拆分保留（重指派锚点＋按锚点份额减量），
                //   不整 Task 连坐合法成员。拆分成功的 Task 从整撤集合排除（其份额/血缘已在 helper 内同步）。
                var splitIds = SplitMergedTasksForRevokedAnchors(tasks, allocationShares, mergeLineage, toRevoke, request);
                var revokeIds = new HashSet<string>(
                    revokeTargets.Where(t => !splitIds.Contains(t.FinalDraftId)).Select(t => t.FinalDraftId), StringComparer.Ordinal);
                tasks.RemoveAll(t => revokeIds.Contains(t.FinalDraftId));
                allocationShares.RemoveAll(s => revokeIds.Contains(s.FinalDraftId));
                taskDependencies.RemoveAll(d =>
                    revokeIds.Contains(d.UpstreamFinalDraftId) || revokeIds.Contains(d.DownstreamFinalDraftId));
                RevokeSharedSupplyForParents(constraints, toRevoke);
                RevokePiStageCommitForParents(piLedgerSource, constraints, toRevoke, tasks);

                // 被局部撤销的需求登记「已剔除」（与 check #5 同集合/语义，未排定 ⇒ 允许 Σ ≤ NetOutput）。
                foreach (var p in toRevoke) { materialRemovedDemandKeys.Add(p); revokedAll.Add(p); }

                // 共享合批成员：被撤 Task 自身合批登记移除；存活合批 Task 按真实成员份额减物理量/ATS＋清血缘
                //   （§2.3：不只清 mergeLineage，须同步减存活共享 Task 的 Quantity/PlannedProcessQty/份额）。
                foreach (var id in revokeIds) mergeLineage.Remove(id);
                ReduceSharedTaskForRevokedMembers(tasks, allocationShares, mergeLineage, toRevoke, request);

                // 真实 U（§2.2 增量口径：扣已报、仅追加差额）。
                //   §2.1-B：第 0 轮用触发诊断（K06 缺料 / DEPORD 越序）；其后各轮是「被撤供给→父祖失供」
                //   的供给闭包传播，统一记 PHASE5_SHARED_SUPPLY_LOCAL_UNCLOSED（K06 触发时全程同码，行为不变）。
                var iterReason = closureIter == 0 ? reasonCode : "PHASE5_SHARED_SUPPLY_LOCAL_UNCLOSED";
                foreach (var p in toRevoke)
                {
                    AppendRevokeUnscheduledIncrement(p, iterReason,
                        request, allocationShares, unscheduledTasks, materialInsufficientUnscheduled);
                }

                // §2.4：撤销后**重建剩余真实必要量**并重算缺料，不复用旧缓存。
                var landedShareRe = new Dictionary<string, decimal>(StringComparer.Ordinal);
                var demandKeyBySeqRe = new Dictionary<long, string>();
                var ambiguousSeqRe = new HashSet<long>();
                foreach (var lpd in request.LogicalProductionDemands)
                {
                    if (lpd?.LogicalDemandKey is not string lpdKey) continue;
                    if (demandKeyBySeqRe.TryGetValue(lpd.AllocationSequence, out var existingDemand)
                        && !string.Equals(existingDemand, lpdKey, StringComparison.Ordinal))
                    {
                        ambiguousSeqRe.Add(lpd.AllocationSequence);
                        continue;
                    }
                    demandKeyBySeqRe[lpd.AllocationSequence] = lpdKey;
                }
                foreach (var share in allocationShares)
                {
                    if (ambiguousSeqRe.Contains(share.AllocationSequence)) continue;
                    if (!demandKeyBySeqRe.TryGetValue(share.AllocationSequence, out var shareDemand)) continue;
                    landedShareRe[shareDemand] = landedShareRe.GetValueOrDefault(shareDemand) + share.ComponentQty;
                }
                var nextReady = ComputeLedgerReadyTimes(request, tasks, constraints, reportSupplyGaps: true, landedShareRe,
                    out var nextEdges, out var nextRefused, out var nextHardBlockedChildren, out var nextHardBlocked);
                currentEdges = nextEdges;
                finalReady = nextReady;
                finalHardBlocked = nextHardBlocked;
                finalLanded = landedShareRe;

                // 失供父祖扩进闭包（排除已撤，避免重复）；无新增 ⇒ 收敛退出。
                var next = CollectViolatingParents(nextEdges);
                // §2.1：失供也可能被归为「账不可证」（消费来源随撤销消失，如 G 消费的 P 产出被撤）。
                //   只对「子件已被撤」的边扩闭包；既有真实错账（子件未被撤）不在此列，
                //   仍由 CheckUnprovableLedgerEdges 硬拒，不借闭包放行。
                foreach (var pair in nextHardBlocked)
                {
                    if (revokedAll.Contains(pair.Child) && !HasProvablySufficientAlternative(pair.Parent, pair.Child))
                        next.Add(pair.Parent);
                }
                // §2.1：子件被撤后时间线为空 ⇒ 归 EmptyTimeline（只进 refused，不进 hardBlockedPairs）。
                //   其消费父件因此失供，须扩闭包。仅对「子件已被撤」触发，不碰未撤子件的既有未证口径。
                //   有可证足量替代供给的父件保留（§2.5 矩阵第2行）。
                foreach (var child in nextRefused.Concat(nextHardBlockedChildren))
                {
                    if (!revokedAll.Contains(child)) continue;
                    foreach (var kv in constraints.CrossMaterialEdges)
                    {
                        if (string.Equals(kv.Key.Child, child, StringComparison.Ordinal)
                            && !HasProvablySufficientAlternative(kv.Key.Parent, kv.Key.Child))
                            next.Add(kv.Key.Parent);
                    }
                }
                next.ExceptWith(revokedAll);
                toRevoke = next;
            }

            return (true, currentEdges, finalReady, finalHardBlocked, finalLanded);
        }

        // 0号位 v2.24 §2.2 反例③：已被证明「已知不足」的边，不得因算不出时点而退回 upEnd 静默放行。
        var insufficientViolation = CheckKnownInsufficientEdges(
            knownInsufficientEdges, tasks, taskDependencies, constraints);
        if (insufficientViolation != null)
        {
            // ── 2026-12-16（0号位 补丁说明：真实 U 局部处理）──────────────────────────
            //   要求原文：「真实 U 局部处理须保护共享、锁、批、资源占用、全部账及父祖依赖，
            //   **复核无误才可继续，否则保持 FAILED**」。
            //   本段：对**真正被使用**（存在 TaskDependency 配对）的违例父件做局部撤销 ——
            //   剔其 Task/Share/Dependency + 对称扣回四账 + 计真实 U；随后**复核**。
            //   复核仍有违例 ⇒ **保持原 FAILED**（不放松校验、不删必要边、不动容差）。
            //   锁定 Task 一律不撤（见下方 locked 守卫）；无法安全撤 ⇒ 保持 FAILED。
            // ── 0号位 r15099 裁决 v1.2 §2.1：父祖真实依赖闭包，不是删除悬空边 ──────────────
            //   P 依赖 C、G 依赖 P：P 撤销后仅删 P→G 的边**不能证明 G 仍有供给**。
            //   故从真正被撤的供给出发，撤销后**重算**缺料（§2.4：不复用旧 knownInsufficientEdges/缓存），
            //   失供且无合法替代的父祖纳入受影响闭包再撤，迭代到稳定；**有界收敛**。
            //   锁定/不可安全隔离 ⇒ 保持原硬拒绝。独立合法需求不牵连。
            // §2.1-B：复用共用闭包 RunSupplyClosure（与 DEPORD 同一份迭代，逐字抽出，K06 行为不变）。
            //   seed = 真正被使用（存在 TaskDependency 配对或四账真实消费）的违例父件。
            var toRevoke = CollectViolatingParents(knownInsufficientEdges);
            if (toRevoke.Count == 0)
            {
                return insufficientViolation;
            }

            var closure = RunSupplyClosure(toRevoke, "PHASE5_SHARED_SUPPLY_LOCAL_UNCLOSED");
            if (!closure.Converged)
            {
                return insufficientViolation;
            }

            // 复核（用重算后的边）：仍有违例 ⇒ 保持原 FAILED（不得借局部隔离强行发布）。
            var recheck = CheckKnownInsufficientEdges(
                closure.FinalEdges, tasks, taskDependencies, constraints);
            if (recheck != null)
            {
                return insufficientViolation;
            }
        }

        // 2026-12-12（0号位 v1.9 I-2）：**账口径不可证**（错账 / 边身份未知 / 超容量）不得按
        //   「无 ledgerReady ⇒ 退 upEnd/prefix」放行；也不能因无 TaskDependency 而漏检。
        //   范围：父件已实际落 Task 且真实跨物料边存在；时间未知/真实无账不在此集合（原保守口径保留）。
        var unprovableViolation = CheckUnprovableLedgerEdges(hardBlockedLedgerPairs, tasks, constraints);
        if (unprovableViolation != null)
        {
            return unprovableViolation;
        }
        var dependencyViolation = CheckTaskDependencies(
            tasks, taskDependencies, ledgerReadyForValidation, constraints.DemandMaterialFloor,
            // 2026-12-08：失败时连带输出该边的台账明细（事件 / 各家份额 / required）。
            // 2026-12-09：同时传已落份额，使**报文里的 required 与判定同源**（reqBasis=LANDED）。
            constraints, request, landedOriginalShareByDemand,
            violatingDownstreamSink: new HashSet<string>(StringComparer.Ordinal));
        if (dependencyViolation != null)
        {
            // ── 2026-12-16（0号位 v1.9 H2「DEPORD 与独立合法件」）────────────────────
            //   DEPORD 原先一条边违例即整域作废（实测 476,861 Task 中仅 1 条边违例却让整域 0 任务）。
            //   此处对违例**下游需求**做局部隔离：剔其 Task/Share/Dependency + 回滚四账 +
            //   清合批成员 + 登记已剔除 + 计真实 U，随后**复核**；
            //   仍有违例或命中锁定 ⇒ **保持原 FAILED**，不放宽 DEPORD、不伪造时间。
            // §2.1-B：DEPORD 与 K06 共用同一闭包 RunSupplyClosure —— 撤违例下游(depSink)后，
            //   按被撤真实供给、依赖、四账、合批血缘**迭代追溯失供父祖**（如 G 依赖被撤的 P），
            //   不再只删 P→G 边留 G 声称产出。锁定/账安全守卫在闭包内逐轮检查（与 K06 一致）。
            var depSink = new HashSet<string>(StringComparer.Ordinal);
            CheckTaskDependencies(tasks, taskDependencies, ledgerReadyForValidation,
                constraints.DemandMaterialFloor, constraints, request, landedOriginalShareByDemand,
                violatingDownstreamSink: depSink);
            if (depSink.Count == 0)
            {
                return dependencyViolation;
            }

            var depClosure = RunSupplyClosure(depSink, "PHASE5_DEPORD_LOCAL_ISOLATED");
            if (!depClosure.Converged)
            {
                return dependencyViolation;
            }

            // 复核用**本轮新值**（闭包重算的 ready/落定量/缺料），不复用旧时点、不只删边（裁决 §2.1-B）：
            //   ① DEPORD 时序——以本轮 ready 复验存活依赖；仍有违例 ⇒ 保持原 FAILED。
            var depRecheck = CheckTaskDependencies(
                tasks, taskDependencies, depClosure.FinalReady, constraints.DemandMaterialFloor,
                constraints, request, depClosure.FinalLandedShare);
            if (depRecheck != null)
            {
                return dependencyViolation;
            }
            //   ② 供给缺料——撤供给后不得遗留「已知不足」边（完整受影响范围复验）。
            var depSupplyRecheck = CheckKnownInsufficientEdges(
                depClosure.FinalEdges, tasks, taskDependencies, constraints);
            if (depSupplyRecheck != null)
            {
                return dependencyViolation;
            }
        }

        // 8. P0-04（0号位 2026-10-08 §七）：**最终物理数量闭合**（Final Quantity Closure 链）。
        //
        //    §七 原文：「对于每个 Execution Batch 及其工序链：不存在重复批身份下的第二套完整链；
        //    并且对同一需求：每个业务工序层面，Σ各 Execution Batch Quantity 必须与该 Demand 对应数量一致」。
        //
        //    实现要点：
        //    · 以 Task 的**真实需求构成**归集数量（`GetTaskDemandComposition`，含 merge 血缘），
        //      **不是** `Task.Quantity` —— 合批 Task 的 Quantity 是多个需求之和，直接相加会误判。
        //    · 逐「需求 × 工序（StageCode/OperationCode）」归集：`Task.Quantity` 在**同批各工序**上
        //      恒等于该批净产出 ⇒ 逐工序 Σ 应严格等于该需求 NetOutputQty。
        //    · 已完全排定的需求 ⇒ **严格闭合**（|Σ − NetOutputQty| ≤ 1e-3）。
        //      未排定（Phase2 未排 ∪ Phase4 未修）的需求 ⇒ 允许**小于**（部分执行批失败是合法业务结果，
        //      其未排程状态由 `UnscheduledTasks` 出口表达），但**绝不允许大于**
        //      —— 这正是 P0-03 重复生产（Batch-001 被 Phase2 与 Phase4 各生成一套）的数值指纹：
        //      10 件需求产出 15 件 ⇒ 逐工序 Σ=15 > 10 ⇒ 本条硬拒。
        //    · **刻意不做**「(需求, 批键, 工序) 唯一性」检查：Phase4 的有限 Split（`TrySplitOperation`）
        //      会在同一 (需求, 批键, 工序) 下**合法**产生多个部分 Task，按键唯一会误杀合法拆分。
        //      §七 的「第二套完整链」在本条下必然表现为**数量超额** ⇒ 由本条拦下，无需另设唯一性判据。
        var demandByKeyForClosure = request.LogicalProductionDemands
            .GroupBy(d => d.LogicalDemandKey)
            .ToDictionary(g => g.Key, g => g.First());

        var compositionByDemandOp =
            new Dictionary<(string DemandKey, string StageCode, string OperationCode), decimal>();

        foreach (var task in tasks)
        {
            using var _tClosure = Phase5ValidateProfiler.Enter("ClosureQty");
            if (task.IsVirtual) continue;   // 虚拟节点（StageTimingNode）非生产载体，不参与数量闭合

            foreach (var (compositionDemand, qty) in GetTaskDemandComposition(task, demandByKeyForClosure, mergeLineage, constraints.RawBatchNetByExecutionBatchKey, execQtyByBatchOpForClosure, constraints))
            {
                var opKey = (compositionDemand.LogicalDemandKey, task.StageCode, task.OperationCode);
                compositionByDemandOp.TryGetValue(opKey, out var accumulated);
                compositionByDemandOp[opKey] = accumulated + qty;
            }
        }

        // ── 2026-11-11 PV999487 定位：**扫完所有需求再返回**，并把每条不闭合的明细记下来 ──
        //   原实现遇到第一条不闭合就 `return`，只报了 `999487_126`（25.5 vs 51）一条，
        //   无法知道「一共多少条、各自长什么样」。改成：全部扫完、逐条登记、最后仍返回**第一个**错误
        //   （`ErrorMessage` 逐字与改前相同，返回值语义不变）。
        string? firstClosureError = null;
        Dictionary<string, List<FinalTaskDraft>>? tasksByDemandForDiag = null;

        // 2026-11-18（FAMILY_CYL 离线重放 DEMAND_STAGE_QTY_GAP 定位）：check#5 剔除的缺料 Task（含级联下游）
        //   所属需求，实际已「未排」——但其键不在 `unscheduledDemandKeys`（那是剔除之前算的）。
        //   不并入 ⇒ 第 8 项把「因缺料少排」误判成「已排却缺量」硬拒（实测 999561_256305/TJ_ASSY 10<20）。
        //   并入后走「未排定 ⇒ 允许 ≤」（仍保留 `> expectedQty` 的超产拦截）。
        //   ⚠ 集合 `materialRemovedDemandKeys` 在方法头声明、在 check#5 剔除块内按「被删 Task 的 SourceDraftId」
        //     填充（不依赖 share 是否存在）——此处不再重复声明。

        foreach (var demandGroup in compositionByDemandOp.GroupBy(kvp => kvp.Key.DemandKey))
        {
            if (!demandByKeyForClosure.TryGetValue(demandGroup.Key, out var closureDemand))
            {
                continue;   // 构成里出现请求外的需求键（异常数据）⇒ 跳过闭合校验
            }

            var expectedQty = closureDemand.NetOutputQty;
            var demandIsUnscheduled = unscheduledDemandKeys.Contains(demandGroup.Key)
                || (materialRemovedDemandKeys?.Contains(demandGroup.Key) ?? false);
            SolverDiagnostics.ClosureBreakRecord? record = null;

            foreach (var opKvp in demandGroup)
            {
                var opQty = opKvp.Value;

                if (demandIsUnscheduled)
                {
                    if (opQty > expectedQty + 0.001m)
                    {
                        record ??= new SolverDiagnostics.ClosureBreakRecord
                        {
                            DemandKey = demandGroup.Key,
                            NetOutputQty = expectedQty,
                            JudgedUnscheduled = true
                        };
                        record.Ops.Add((opKvp.Key.StageCode, opKvp.Key.OperationCode, opQty));
                        firstClosureError ??= $"需求 {demandGroup.Key} 未排定却产出超额 FinalTask: "
                            + $"工序 ({opKvp.Key.StageCode}/{opKvp.Key.OperationCode}) Σ数量={opQty} > 需求 NetOutputQty={expectedQty}"
                            + "（重复执行批链 ⇒ 物理生产数量被放大）";
                    }
                }
                else if (Math.Abs(opQty - expectedQty) > 0.001m)
                {
                    record ??= new SolverDiagnostics.ClosureBreakRecord
                    {
                        DemandKey = demandGroup.Key,
                        NetOutputQty = expectedQty,
                        JudgedUnscheduled = false
                    };
                    record.Ops.Add((opKvp.Key.StageCode, opKvp.Key.OperationCode, opQty));
                    firstClosureError ??= $"需求 {demandGroup.Key} 工序 ({opKvp.Key.StageCode}/{opKvp.Key.OperationCode}) 数量未闭合: "
                        + $"Σ各 Execution Batch Quantity={opQty}, 需求 NetOutputQty={expectedQty}";
                }
            }

            if (record is not null)
            {
                // 惰性建索引：只在真的出现不闭合时才付这次 O(n)，正常跑批零开销
                tasksByDemandForDiag ??= tasks
                    .GroupBy(t => t.SourceDraftId)
                    .ToDictionary(g => g.Key, g => g.ToList());

                if (tasksByDemandForDiag.TryGetValue(demandGroup.Key, out var demandTasks))
                {
                    foreach (var t in demandTasks)
                    {
                        record.Tasks.Add(new SolverDiagnostics.TaskDetail
                        {
                            FinalDraftId = t.FinalDraftId,
                            Quantity = t.Quantity,
                            StageCode = t.StageCode ?? string.Empty,
                            OperationCode = t.OperationCode ?? string.Empty,
                            RouteCode = t.RouteCode,
                            PathId = t.PathId,
                            ExecutionBatchDraftKey = t.ExecutionBatchDraftKey,
                            PlannedStartTime = t.PlannedStartTime,
                            PlannedEndTime = t.PlannedEndTime
                        });
                    }
                }

                SolverDiagnostics.RecordClosureBreak(record);
            }
        }

        // ── 2026-11-11 P0-04 第 8 项：**判定改用三层闭合**（0号位《P0-04与多Routing数量闭合审核判定 v1.0》§3）──
        //   上面那段「按 (需求, 工序) 聚合、每工序都要等于 NetOutputQty」**降级为诊断视角**：
        //     它把「一条需求拆多批、各批选不同合法 Path」误判成失败（FAMILY_CYL 200 条即此形态）。
        //     但仍保留收集，因为它能给出「哪些需求的工序量对不上」的清单，便于定位。
        //   ⇒ 真正的放行/拦截由 `ValidateDemandStageClosure` 的三层（L2 批完整链 / L1 需求Stage净量 / L3 工序份额）决定。
        var threeLayerResult = ValidateDemandStageClosure(tasks, request, unscheduledDemandKeys, mergeLineage, constraints, materialRemovedDemandKeys);
        if (threeLayerResult is not null)
        {
            if (firstClosureError is not null)
            {
                threeLayerResult = new ValidationResult
                {
                    IsValid = false,
                    ErrorMessage = threeLayerResult.ErrorMessage
                        + " ｜ [按工序聚合视角] " + firstClosureError
                };
            }
            return threeLayerResult;
        }

        // ── check #9（0号位 v1.2 §二.3/§二.4，2026-11-19 落地）：**新增可执行批净量必须整数** ──
        //   范围＝**非续作需求（`IsContinuation=false`）且需求净量为整数**：
        //     这类需求若被拆出小数批（如 `1→0.5+0.5`、`13→4.3333`），一律硬拒，不得靠取整/放大容差掩盖。
        //   豁免＝①A/B 续作需求的冻结小数剩余（如 13.5，不得篡改既存事实）；
        //          ②`PlannedProcessQty`（Stage 良率投入侧）允许小数 —— 本项只看 `Quantity`（净产出侧）。
        //   ── 0号位 v1.7（2026-11-19）口径更新：**第二类原生小数同样必须整数执行** ──
        //     逐字：「逐批净生产量 b_i 为正整数，且 Σb_i = Q_exec」「V1 按本次新成批原始需求净量是否为整数区分」。
        //     ⇒ 判据由「需求净量为整数」扩为「**所有非续作、净量 > 0 的需求**」：
        //        第一类拆批应得整数批；第二类应得 `ceil(Q_original)` 分配出的整数批；
        //        任何仍为小数的执行批 Task 一律硬拒（含 Phase4 再拆、合批、资源补齐各路径的漏网）。
        //     豁免不变：A/B 续作（`IsContinuation`）保持冻结事实；`PlannedProcessQty` 投入侧允许小数。
        var integerNetDemandKeys = request.LogicalProductionDemands
            .Where(d => !d.IsContinuation && d.NetOutputQty > 0m)
            .Select(d => d.LogicalDemandKey)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var t in tasks)
        {
            if (string.IsNullOrEmpty(t.SourceDraftId) || !integerNetDemandKeys.Contains(t.SourceDraftId))
                continue;
            // 0号位 v1.7 豁免（逐字）：「对 A/B 历史续作**或锁定批**，保持冻结身份/真实工序进度，不套新成批圆整」
            //   ⇒ 锁定锚点（`constraints.LockedTasks` 的 (DraftId, Stage, Operation)）是既成事实，原值放行。
            if (constraints.LockedTasks.ContainsKey((t.SourceDraftId, t.StageCode ?? string.Empty, t.OperationCode ?? string.Empty)))
                continue;
            if (t.Quantity == decimal.Truncate(t.Quantity))
                continue;
            return new ValidationResult
            {
                IsValid = false,
                ErrorMessage = $"FRACTIONAL_EXECUTION_BATCH_QTY|task={t.FinalDraftId}|demand={t.SourceDraftId}"
                                + $"|batch={t.ExecutionBatchDraftKey ?? "-"}|qty={t.Quantity}"
            };
        }

        // 2026-11-19：**按需求去重**——check#5 每删一个 Task 加一条、级联再各加一条，一个 N 工序需求全删
        //   会产生 N 条同 DraftId 的未排行。§17.4 数量闭合是**需求级**（一需求一账行）；重复行被落库侧
        //   按需求把 Q、S 各累加 N 次 ⇒ `uBase = N×(Q−S)` ⇒ U 放大成 N 倍 ⇒ Inv2 超（真库实测 3 工序需求
        //   U 恰为 3×(Q−S)，且 check#5 逐 Task 追加、级联再追加，正是 3 条重复的来源）。
        //   去重口径：同 DraftId 合并为一条，UnscheduledQty 求和（= 该需求被剔除份额总和）。
        var dedupedMaterialUnscheduled = materialInsufficientUnscheduled.Count > 0
            ? materialInsufficientUnscheduled
                .GroupBy(u => u.DraftId, StringComparer.Ordinal)
                .Select(g => new UnscheduledTaskResult
                {
                    DraftId = g.Key,
                    Reason = g.First().Reason,
                    UnscheduledQty = g.Sum(x => x.UnscheduledQty),
                })
                .ToList()
            : null;

        return new ValidationResult
        {
            IsValid = true,
            MaterialInsufficientUnscheduled = dedupedMaterialUnscheduled
        };
    }

    /// <summary>
    /// **P0-04 测试入口**（0号位 2026-10-08 §十二 第 8 行：「重复Batch ⇒ 必须被最终硬校验拒绝」）。
    ///
    /// 为什么要这个入口：P0-03 修好之后，「重复执行批链」在**正式 SolveAsync 路径上已不可达**
    ///   （Phase4 只修失败批 ⇒ 不会再生成已成功批的第二套链）。因此「硬校验确实会拒绝」这一性质
    ///   **只能**用**手工构造的重复 Task 集合**直接驱动校验器来证明 —— 否则该守卫永不被触发、也就永不被验证。
    ///   这不是「绕过正式路径」，而是「给守卫本身造一次真实输入」（§十二 另 8 条仍全部走 `SolveAsync`）。
    ///
    /// 仅供 `LPS.APS.Tests`（`InternalsVisibleTo`）使用；生产路径仍只经 <see cref="Compress"/>。
    /// </summary>
    internal static (bool IsValid, string ErrorMessage) ValidateHardResultForTest(
        List<FinalTaskDraft> tasks,
        List<AllocationTaskShare> allocationShares,
        List<FinalTaskPeggingDraft> taskDependencies,
        DomainSolveRequest request,
        ConstraintContext constraints,
        HashSet<string> unscheduledDemandKeys,
        Dictionary<string, List<(string DemandKey, decimal ShareQty)>> mergeLineage,
        IReadOnlyList<UnscheduledTaskResult>? unscheduledTasks = null,
        // v1.9 §6.2 / H2：可选带入 PI 累计账载体，使「局部撤销同步 PI 账」可被端到端断言。
        InitialScheduleResult? piLedgerSource = null)
    {
        var validation = new PhaseFiveCompression().ValidateHardResult(
            tasks, allocationShares, taskDependencies, request, constraints,
            unscheduledDemandKeys, mergeLineage, unscheduledTasks ?? Array.Empty<UnscheduledTaskResult>(),
            piLedgerSource: piLedgerSource);

        return (validation.IsValid, validation.ErrorMessage);
    }

    /// <summary>
    /// **I-06 测试入口**（主账 v1.27 I-06「剔除出口也须有真实键/量/原因」）：
    /// 在 <see cref="ValidateHardResultForTest"/> 基础上**回传** check#5 缺料剔除产生的未排行，
    /// 使「剔除后该需求 U&gt;0 且原因可读」可被断言。
    /// <para>仅测试用；生产路径仍只经 <see cref="Compress"/>。</para>
    /// </summary>
    internal static (bool IsValid, string ErrorMessage, IReadOnlyList<UnscheduledTaskResult> MaterialUnscheduled)
        ValidateHardResultForTestWithMaterialU(
            List<FinalTaskDraft> tasks,
            List<AllocationTaskShare> allocationShares,
            List<FinalTaskPeggingDraft> taskDependencies,
            DomainSolveRequest request,
            ConstraintContext constraints,
            HashSet<string> unscheduledDemandKeys,
            Dictionary<string, List<(string DemandKey, decimal ShareQty)>> mergeLineage,
            IReadOnlyList<UnscheduledTaskResult>? unscheduledTasks = null,
        // v1.9 §6.2 / H2：可选带入 PI 累计账载体，使「局部撤销同步 PI 账」可被端到端断言。
        InitialScheduleResult? piLedgerSource = null)
    {
        var validation = new PhaseFiveCompression().ValidateHardResult(
            tasks, allocationShares, taskDependencies, request, constraints,
            unscheduledDemandKeys, mergeLineage, unscheduledTasks ?? Array.Empty<UnscheduledTaskResult>(),
            piLedgerSource: piLedgerSource);

        return (validation.IsValid, validation.ErrorMessage,
            (IReadOnlyList<UnscheduledTaskResult>?)validation.MaterialInsufficientUnscheduled
            ?? Array.Empty<UnscheduledTaskResult>());
    }

    /// <summary>
    /// 验证结果
    /// </summary>
    private class ValidationResult
    {
        public bool IsValid { get; set; }
        public string ErrorMessage { get; set; } = string.Empty;

        /// <summary>
        /// check #5（物料时序）判「物料不足/未闭合」时，不整域废，而是把涉事 Task 的**全部构成需求**转为未排
        /// （冻结文档 v1.42/v2.7「缺料→阻断该需求、其它独立 Task 继续」＋ v1.7 §41「产能/物料不足=Success+未排」，U-003 不得丢数）。
        /// Compress 据此在保留其它 Task 的前提下，把本集合追加进 `UnscheduledTasks`。
        /// </summary>
        public List<UnscheduledTaskResult>? MaterialInsufficientUnscheduled { get; set; }
    }
}
