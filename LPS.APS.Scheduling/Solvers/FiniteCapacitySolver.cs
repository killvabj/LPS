using LPS.APS.Core.Interfaces;
using LPS.APS.Core.Dto;

namespace LPS.APS.Scheduling.Solvers;

/// <summary>
/// 有限产能排程求解器（1号位核心实现）
/// 实现文档：《APS_V1_1号位有限产能排程开发实施包_v1.2_20260906_PI_Position执行起点上下文冻结对齐版.md》
///
/// 职责：
/// - 接收2号位传来的 LogicalProductionDemands
/// - 执行五阶段有限产能排程（Phase 1-5）
/// - 返回 FinalTaskDraft + AllocationTaskShare + ExplanationFacts
///
/// 架构红线：
/// - 纯内存计算，严禁任何I/O操作
/// - 不读库、不写库，只对内存对象排资源和时间
/// - 设备负荷率必须 ≤ 100%（这是算法正确性保证，不是业务校验）
///
/// 【生产入口】<see cref="SolveAsync"/> 是唯一排程入口（Phase 1-5 五阶段流程）。
/// 早期单方法版本 Solve() / Reschedule() 及其依赖（TimeSlotFinder / IntervalTree / PriorityTaskQueue /
/// ScopeConstraint / SetupOptimizer 实例字段）已随死代码清理批次删除；需回溯请查 SVN 历史。
/// </summary>
public class FiniteCapacitySolver : IFiniteCapacityScheduler
{
    /// <summary>
    /// 测试/开发注入：覆盖 K07 只读探针开关（<c>null</c> ⇒ 读环境变量 <c>APS_K07_PROBE</c>）。
    /// **只影响诊断正文，不影响排程判定**；不是生产参数、不落库。
    /// </summary>
    internal bool? K07ProbeOverride { get; set; }

    /// <summary>测试/开发注入：直接指定 K07 探针模式（含 CompareAll）；优先级高于 <see cref="K07ProbeOverride"/>。</summary>
    internal K07ProbeMode? K07ProbeModeOverride { get; set; }

    /// <summary>
    /// 测试/开发注入：开启跨物料数量闸（0号位 v2.8 §3 Q11）。
    /// <c>null</c>/<c>false</c> ⇒ 保留改前行为（只按时间下界判齐套）。**不是生产参数、不落库、未正式启用**。
    /// </summary>
    internal bool? CrossMaterialQuantityGateOverride { get; set; }

    /// <summary>
    /// 测试/开发注入：K06 P4 受控入口（0号位 v2.9 §3）。
    /// <c>null</c>/<see cref="K06P4Mode.Off"/> ⇒ 生产行为逐字不变。**不是正式启用授权、不落库**。
    /// </summary>
    internal K06P4Mode? K06P4ModeOverride { get; set; }

    /// <summary>
    /// 把 Phase2 的份额字典（`FinalDraftId → (DemandKey, ShareQty)`）转成 K06 事件所需的
    /// `AllocationTaskShare`。
    ///
    /// <para>**份额身份只按真实分配行反查**（v1.31 K06-4）：在该需求的 `AllocationLineage` 中取
    /// `AllocationSequence &gt; 0` 且 `Quantity == ShareQty` 的**唯一**一行。唯一 ⇒ 用该序号；
    /// 查不到/同量多义 ⇒ 留 <c>0</c>（未知），由 `BuildQuantityTimeEvents` 判
    /// `K06_SHARE_IDENTITY_UNKNOWN`。**不取 First、不认 0 为合法序号、不用需求键顶替份额**。</para>
    /// </summary>
    internal static List<AllocationTaskShare> BuildK06Shares(
        InitialScheduleResult scheduleResult, DomainSolveRequest request)
    {
        if (scheduleResult.AllocationTaskShare is not { Count: > 0 } shareMap)
        {
            return new List<AllocationTaskShare>();
        }

        // ── 2026-12-04（v2.15 §3 键域纠正）：份额表键是 **LDK**，`AllocationLineage.DemandKey`
        //   是**原始需求键**（`PeggingOrchestrator.cs:20375` vs `:21417`）——
        //   旧实现按原始键分组、再用 LDK 查 ⇒ 恒不命中 ⇒ seq 恒 0 ⇒ 全部份额被拒
        //   （合批的数量-时间事件在生产上静默消失）。
        //   现以 LPD 为桥：LDK → LPD → 其自身 `AllocationSequence` → 该序号的真实分配行。
        //   **序号是身份，不再按 `Quantity` 相等反推**（v1.31 K06-4 已禁止）。
        var lpdByLdk = K06BatchLedger.BuildLpdByLogicalKey(request);

        var lineageBySeq = new Dictionary<long, AllocationLineage>();
        var ambiguousSeq = new HashSet<long>();
        foreach (var row in request.AllocationLineage ?? Array.Empty<AllocationLineage>())
        {
            if (row is null || row.AllocationSequence <= 0) continue;
            if (lineageBySeq.TryGetValue(row.AllocationSequence, out var existing))
            {
                if (!string.Equals(existing.DemandKey, row.DemandKey, StringComparison.Ordinal)
                    || existing.Quantity != row.Quantity)
                {
                    ambiguousSeq.Add(row.AllocationSequence);   // 同序号互相矛盾 ⇒ 多义，不挑 First
                }
                continue;
            }
            lineageBySeq[row.AllocationSequence] = row;
        }

        var shares = new List<AllocationTaskShare>();
        foreach (var kv in shareMap)
        {
            foreach (var (demandKey, shareQty) in kv.Value)
            {
                var seq = 0L;
                if (lpdByLdk.TryGetValue(demandKey, out var lpd))
                {
                    var lpdSeq = lpd.AllocationSequence;
                    if (lpdSeq > 0
                        && !ambiguousSeq.Contains(lpdSeq)
                        && lineageBySeq.TryGetValue(lpdSeq, out var row)
                        && (string.IsNullOrEmpty(lpd.DemandKey)
                            || string.Equals(lpd.DemandKey, row.DemandKey, StringComparison.Ordinal)))
                    {
                        seq = lpdSeq;
                    }
                }

                shares.Add(new AllocationTaskShare
                {
                    FinalDraftId = kv.Key,
                    AllocationSequence = seq,
                    ComponentQty = shareQty
                });
            }
        }
        return shares;
    }

    /// <summary>
    /// 测试/开发注入：把 P2 正排/倒排入口切到统一原语（v2.8 §2.2 生产候选适配器）。
    /// <c>null</c> ⇒ <see cref="K07AdapterMode.Off"/>（旧路径逐字不变）。**不是生产参数、不落库、未正式启用**。
    /// </summary>
    internal K07AdapterMode? K07AdapterModeOverride { get; set; }

    /// <summary>
    /// 执行单域有限产能排程（IFiniteCapacityScheduler接口实现）
    /// 文档：《APS_V1_1号位有限产能排程开发实施包_v1.2_20260906_PI_Position执行起点上下文冻结对齐版.md》§六 五阶段流程
    /// </summary>
    public async Task<DomainSolveResult> SolveAsync(
        DomainSolveRequest request,
        CancellationToken cancellationToken = default)
    {
        // ── 2026-11-05 运行中进度信标 ──
        //   背景：Run 999401 第 1 域进入本方法后日志 15 分钟一行不动，外部无法区分「在算」与「卡死」。
        //   开关 `APS_SOLVER_BEACON=1` 时，每 30 秒往 stdout 打一行 ASCII：
        //     phase      —— 当前阶段（Phase1..Phase5）
        //     p2=x/y     —— Phase2 已处理需求 / 总需求
        //     p4=x/y     —— Phase4 已修复单元 / 总单元
        //     trials     —— 批方案候选试排累计次数
        //     slotSearch / attempts —— 找槽检索次数 / 尝试次数
        //   未设该环境变量时 `StartBeacon()` 返回 null，`using var` 对 null 是空操作 ⇒ **零行为变化**。
        using var beacon = SolverDiagnostics.StartBeacon();

        // ── V1_4 NEW-06：**未开计数作用域时自动建立** ──
        //   复审 NEW-06 判词（本号位核对：**成立**）：V1_3 的预算快照只写 `SolverDiagnostics.Current`
        //   （`AsyncLocal`），而正常生产 Run **从未** `BeginScope()` ⇒ 全部记录静默丢弃 ⇒
        //   预算诊断**不是**生产 Run 的正式快照。
        //   ⇒ 入口自动建作用域（调用方**已开**则沿用其作用域，压测工装读计数的语义不变），
        //     使 Phase 计时 / 计数器 / 预算快照在**任何** Run 下都被记录（作用域在本方法返回前释放）。
        //   成本：每次 Run 一个小对象 + 5 个 Phase 计时器（相对一次完整排程可忽略）；
        //     另有一条**与作用域无关**的进程级可检索快照（`SolverDiagnostics.LastRunBudgetSnapshot`）。
        // ── R11（2026-10-29）：三类分类的「取消/超时」一半 ──
        //   超时与人工取消在求解器内部同形（都是 `OperationCanceledException`），
        //   只有调用方的 `CancellationTokenSource` 知道是哪一种。这里只记「在哪一阶段被中断」，
        //   类别由调用方判定；异常**原样上抛**（不吞、不改对外契约、不伪造一个 Success=false 结果）。
        try
        {
            if (SolverDiagnostics.HasScope)
            {
                return await SolveCoreAsync(request, cancellationToken).ConfigureAwait(false);
            }

            using var autoScope = SolverDiagnostics.BeginScope();
            return await SolveCoreAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            SolverDiagnostics.RecordCancellation(SolverDiagnostics.LiveSnapshot?.CurrentPhase ?? "Unknown");
            throw;
        }
    }

    /// <summary>
    /// 五阶段排程主体（V1_4 NEW-06 起由 <see cref="SolveAsync"/> 包裹一层诊断作用域后调用）。
    /// </summary>
    private async Task<DomainSolveResult> SolveCoreAsync(
        DomainSolveRequest request,
        CancellationToken cancellationToken = default)
    {
        var startTime = DateTime.UtcNow;

        // 2026-10-26 取证（2号位 §6.3-5「最小复现切片」/ 1号位 回执 §十一）：**入参原样交宿主一次**。
        //   宿主设了 `SolverDiagnostics.OnSolveRequest` 才生效，默认 null ⇒ 零开销、零行为变化。
        //   放在第一行、Phase1 之前 ⇒ 抓到的是**未被求解器改动过**的原始入参。
        //   ⚠ 本程序集零 I/O 红线不变：这里只回调，不序列化、不落盘。
        SolverDiagnostics.CaptureSolveRequest(request);

        // ── Phase 边界计时（0号位 2026-10-08《未命名的Markdown文件 (2)(1).md》§九 / §十四 第三优先级）──
        //   V1_4 NEW-06 起：`SolveAsync` 入口已保证作用域存在（自动或调用方显式）⇒ `StartPhase()` 恒非 null；
        //   直调本方法（仅测试/内部）时仍按旧口径「无作用域 ⇒ 零开销、零行为影响」。
        //   压测工装在调用 `SolveAsync` 前开 scope 即可拿到 Phase1Ms..Phase5Ms（不触碰 Core 契约 DTO）。

        // ═══════════════════════════════════════════════
        // Phase 1: 硬约束构建
        // ═══════════════════════════════════════════════
        // 2026-10-25 运行中进度探针（2号位 §7.2）：写入当前阶段名，供 `SolverDiagnostics.LiveCounters` 运行中轮询
        //   （⚠ 不是 `Active` —— 那个是 `AsyncLocal`，外部线程读不到）。
        SolverDiagnostics.SetPhase("Phase1");
        // 2026-10-26 取消支持：本方法一直**收着** `cancellationToken` 却从未检查 ⇒ 外层只能杀进程。
        //   这里只在「阶段边界」与「需求/修复单元之间」检查（见 Phase2/Phase4），不进超热内层。
        cancellationToken.ThrowIfCancellationRequested();
        var phase1 = new PhaseOneConstraintBuilder();
        var p1 = SolverDiagnostics.StartPhase();
        ConstraintContext constraints;
        try
        {
            constraints = phase1.BuildConstraints(request);
        }
        catch (SolverInputContractException ex)
        {
            // P0-02（0号位 2026-10-09《APS_V1_2_20261009.md》§三）：输入无法满足冻结契约的唯一标识要求
            //   ⇒ **受控 Fail Closed**（不向外抛未处理异常、**不静默抹除锚点**）。
            SolverDiagnostics.EndPhase(p1, 1);
            return await Task.FromResult(new DomainSolveResult
            {
                Success = false,
                // R11（2026-10-29）：三类分类的「硬不可行」一半 —— 机器可读前缀，类别不靠中文措辞猜。
                ErrorMessage = "[HARD_INFEASIBLE] 输入契约不满足（Fail Closed）：" + ex.Message,
                // R11：硬不可行**不静默** —— 留一条 Error 级痕迹；同时不伪造任何排程结果。
                SolveTraceNotes = new[]
                {
                    new SolveTraceNote
                    {
                        Key = "PHASE1",
                        ReasonCode = "HARD_INFEASIBLE_INPUT_CONTRACT",
                        Message = ex.Message,
                        Level = "Error"
                    }
                },
                Summary = new SolveSummary
                {
                    ElapsedMs = (long)(DateTime.UtcNow - startTime).TotalMilliseconds
                }
            });
        }
        SolverDiagnostics.EndPhase(p1, 1);

        // ── 2026-12-02（K07 生产候选适配器，v2.8 §2.2「再 P4/P5」）──
        //   模式经 `ConstraintContext` 下发：P4/P5 的静态找槽入口直接读，无需改 5 处调用签名。
        //   Off（默认）⇒ 不建会话、不调原语，热路径零额外成本。
        constraints.K07AdapterMode = K07AdapterModeOverride ?? K07AdapterMode.Off;
        constraints.K07AdapterSession = constraints.K07AdapterMode == K07AdapterMode.Off
            ? null
            : new K07AdapterSession();

        // 2026-12-02（v2.8 §3 Q11）：跨物料数量闸，默认关闭。
        constraints.EnforceCrossMaterialQuantityGate = CrossMaterialQuantityGateOverride == true;

        // 2026-12-02（v2.9 §3 K06）：P4 受控入口，默认 Off。
        constraints.K06P4Mode = K06P4ModeOverride ?? K06P4Mode.Off;

        // ═══════════════════════════════════════════════
        // Phase 2: 初始有限产能排程
        // ═══════════════════════════════════════════════
        SolverDiagnostics.SetPhase("Phase2");
        cancellationToken.ThrowIfCancellationRequested();
        var phase2 = new PhaseTwoInitialScheduler
        {
            K07ProbeOverride = K07ProbeOverride,
            K07ProbeModeOverride = K07ProbeModeOverride,
            K07AdapterModeOverride = K07AdapterModeOverride
        };
        var p2 = SolverDiagnostics.StartPhase();
        InitialScheduleResult scheduleResult;
        try
        {
            scheduleResult = phase2.Schedule(request, constraints, cancellationToken);
        }
        catch (SolverInputContractException ex)
        {
            // P0-03（0号位 2026-10-09《APS_V1_2_20261009.md》§三）：Phase2 发现**锁定数量闭合不自洽**
            //   （锁定覆盖量超出需求总量）时同样走**受控 Fail Closed**，不带着负的剩余数量继续排程。
            SolverDiagnostics.EndPhase(p2, 2);
            return await Task.FromResult(new DomainSolveResult
            {
                Success = false,
                // R11：同一类「硬不可行」，来源是 Phase2 的锁定数量闭合不自洽。
                ErrorMessage = "[HARD_INFEASIBLE] 输入契约不满足（Fail Closed）：" + ex.Message,
                SolveTraceNotes = new[]
                {
                    new SolveTraceNote
                    {
                        Key = "PHASE2",
                        ReasonCode = "HARD_INFEASIBLE_INPUT_CONTRACT",
                        Message = ex.Message,
                        Level = "Error"
                    }
                },
                Summary = new SolveSummary
                {
                    ElapsedMs = (long)(DateTime.UtcNow - startTime).TotalMilliseconds
                }
            });
        }
        SolverDiagnostics.EndPhase(p2, 2);

        // ── 2026-12-09（0号位 v2.30 §G6）：Phase2 结束检查点 ──
        //   `APS_SOLVE_CHECKPOINT_DIR` 未设 ⇒ `TryWriteStage` 第一行返回，零分配、零 I/O、零行为变化；
        //   任何写盘异常都在内部吞掉，**不影响求解结果**。
        SolveCheckpoint.TryWriteStage(
            "Phase2",
            request,
            constraints,
            scheduleResult.ScheduledTasks,
            scheduleResult.UnscheduledDemandKeys,
            scheduleResult.PiStageCommitted,
            scheduleResult.AllocationTaskShare,
            batchPolicyRejections: // 2026-12-12（0号位 v1.8 I-4）：三分类 Batch 逐需求诊断随阶段快照保全（带类别前缀）。
            scheduleResult.BatchPolicyMissingDemandKeys.Select(x => "MISSING|" + x)
                .Concat(scheduleResult.BatchPolicyConflicts.Select(x => "CONFLICT|" + x))
                .Concat(scheduleResult.BatchPolicyUnavailableDemandKeys.Select(x => "UNAVAILABLE|" + x))
                .Concat(scheduleResult.BatchPolicyPiContractPendingDemandKeys.Select(x => "PI_PENDING|" + x)));

        // 2026-11-14 探针：Phase2 交付时的同资源重叠（`APS_P5_OVERLAP_PROBE=1` 才写，零行为变更）
        PhaseFiveCompression.ProbeOverlaps("AFTER_PHASE2", scheduleResult.ScheduledTasks);
        // 2026-11-16 探针：Phase2 交付时的跨物料 TaskDependency 越序（`APS_P5_XMAT_PROBE=1` 才写）
        PhaseFiveCompression.ProbeCrossMaterial("AFTER_PHASE2", scheduleResult.ScheduledTasks, request, constraints);

        // ═══════════════════════════════════════════════
        // Phase 3: 可行性与延期诊断
        // ═══════════════════════════════════════════════
        SolverDiagnostics.SetPhase("Phase3");
        cancellationToken.ThrowIfCancellationRequested();
        var phase3 = new PhaseThreeDiagnostics();
        var p3 = SolverDiagnostics.StartPhase();
        var diagnostics = phase3.Diagnose(request, scheduleResult, constraints);
        SolverDiagnostics.EndPhase(p3, 3);

        // ═══════════════════════════════════════════════
        // Phase 4: 有界局部修复
        // ═══════════════════════════════════════════════
        SolverDiagnostics.SetPhase("Phase4");
        cancellationToken.ThrowIfCancellationRequested();
        var phase4 = new PhaseFourLocalRepair();
        var p4 = SolverDiagnostics.StartPhase();
        // 2026-12-02（v2.9 §3.4）：Enforce 模式下先拍 P4 前基线，供被拦需求整体恢复。
        IReadOnlyList<FinalTaskDraft>? preP4Tasks = constraints.K06P4Mode == K06P4Mode.Enforce
            ? scheduleResult.ScheduledTasks.ToList()
            : null;
        var repairResult = phase4.Repair(request, scheduleResult, diagnostics, constraints, cancellationToken);
        SolverDiagnostics.EndPhase(p4, 4);

        // ── 2026-12-02（v2.9 §3 K06）：P4 受控入口闸 ──
        //   默认 Off ⇒ 一段不执行、行为逐字不变。
        //   Validate：只追加一条诊断（事件数/拒绝数），不改任务。
        //   Enforce：缺 ATS 的**修复任务**不进入结果，其需求回落到未排（由 Phase5 按既有口径出原因）。
        //   ⚠ 只拦「P4 新修出来的任务」；已由 Phase2 落定的任务不在此处回滚（回滚需完整事务，另批）。
        if (constraints.K06P4Mode != K06P4Mode.Off)
        {
            var combinedTasks = new List<FinalTaskDraft>(
                scheduleResult.ScheduledTasks.Count + repairResult.RepairedTasks.Count);
            combinedTasks.AddRange(scheduleResult.ScheduledTasks);
            combinedTasks.AddRange(repairResult.RepairedTasks);

            var sharesForGate = BuildK06Shares(scheduleResult, request);
            var gate = K06BatchLedger.EvaluateP4Gate(request, combinedTasks, sharesForGate);

            if (constraints.K06P4Mode == K06P4Mode.Enforce && gate.BlockedDemandKeys.Count > 0)
            {
                // 恢复被拦需求的 P4 前基线（含 P4 移动过的 Phase2 任务），再标未排。
                K06BatchLedger.RestoreDemandBaseline(
                    scheduleResult.ScheduledTasks,
                    preP4Tasks ?? Array.Empty<FinalTaskDraft>(),
                    repairResult.RepairedTasks,
                    gate.BlockedDemandKeys);

                foreach (var key in gate.BlockedDemandKeys)
                {
                    if (!repairResult.StillUnscheduledKeys.Contains(key))
                    {
                        repairResult.StillUnscheduledKeys.Add(key);
                    }
                }
            }

            constraints.TraceNotes.Add(new SolveTraceNote
            {
                Key = "(k06-p4-gate)",
                ReasonCode = "K06_P4_GATE",
                Level = "Info",
                Message = $"K06 P4 受控入口（{constraints.K06P4Mode}）：事件 {gate.Events.Count} 条、"
                          + $"拒绝 {gate.Rejections.Count} 条、涉及需求 {gate.BlockedDemandKeys.Count} 个"
                          + (constraints.K06P4Mode == K06P4Mode.Enforce
                              ? "；缺 ATS 的修复任务已挡在结果外（需求回落未排）"
                              : "；仅诊断，不改任务")
                          + "。供给身份按 AllocationLineage.SupplyType 判定，不用 TimeBasis。"
            });
        }

        // 2026-11-14 探针：Phase4 之后的合并结果（与 Phase5 入口同口径）
        //   —— Phase4 会**原地替换** `scheduleResult.ScheduledTasks` 并把新增批放进 `RepairedTasks`，
        //      故这里必须合并两表才等价于 `Compress` 的 `allScheduledTasks`。
        {
            var combined = new List<FinalTaskDraft>(
                scheduleResult.ScheduledTasks.Count + repairResult.RepairedTasks.Count);
            combined.AddRange(scheduleResult.ScheduledTasks);
            combined.AddRange(repairResult.RepairedTasks);
            PhaseFiveCompression.ProbeOverlaps("AFTER_PHASE4", combined);
            // 2026-11-16 探针：Phase4 之后的跨物料 TaskDependency 越序
            PhaseFiveCompression.ProbeCrossMaterial("AFTER_PHASE4", combined, request, constraints);

            // ── 2026-12-09（0号位 v2.30 §G6）：Phase4 结束检查点（`combined` 就是 P5 真实入参）──
            SolveCheckpoint.TryWriteStage(
                "Phase4",
                request,
                constraints,
                combined,
                repairResult.StillUnscheduledKeys,
                scheduleResult.PiStageCommitted,
                scheduleResult.AllocationTaskShare,
                batchPolicyRejections: // 2026-12-12（0号位 v1.8 I-4）：三分类 Batch 逐需求诊断随阶段快照保全（带类别前缀）。
            scheduleResult.BatchPolicyMissingDemandKeys.Select(x => "MISSING|" + x)
                .Concat(scheduleResult.BatchPolicyConflicts.Select(x => "CONFLICT|" + x))
                .Concat(scheduleResult.BatchPolicyUnavailableDemandKeys.Select(x => "UNAVAILABLE|" + x))
                .Concat(scheduleResult.BatchPolicyPiContractPendingDemandKeys.Select(x => "PI_PENDING|" + x)));
        }

        // ═══════════════════════════════════════════════
        // Phase 5: 压缩空隙与最终评价
        // ═══════════════════════════════════════════════
        SolverDiagnostics.SetPhase("Phase5");
        cancellationToken.ThrowIfCancellationRequested();
        var phase5 = new PhaseFiveCompression();
        var p5 = SolverDiagnostics.StartPhase();
        // R11-2（0号位 2026-10-28 §R11-2）：Run 的 token 必须真正进入 Phase5 —— 此前只有 Phase2/4 收 token，
        //   Phase5 内 `CancellationToken` 0 命中 ⇒ 一旦进入就不可停（PV190 实测单段 12 分钟不可中断）。
        // ── 2026-12-09（0号位 v2.30 §G6）：P5 失败/取消时先保全「失败前状态」再原样上抛 ──
        //   未启用检查点时 `p5EntryTasks` 为空表、`ExecuteWithCheckpoint` 直接执行 ⇒ 零额外复制。
        IReadOnlyList<FinalTaskDraft> p5EntryTasks = Array.Empty<FinalTaskDraft>();
        if (SolveCheckpoint.IsEnabled)
        {
            var entry = new List<FinalTaskDraft>(
                scheduleResult.ScheduledTasks.Count + repairResult.RepairedTasks.Count);
            entry.AddRange(scheduleResult.ScheduledTasks);
            entry.AddRange(repairResult.RepairedTasks);
            p5EntryTasks = entry;
        }

        var finalResult = SolveCheckpoint.ExecuteWithCheckpoint(
            "Phase5",
            request,
            constraints,
            p5EntryTasks,
            () => phase5.Compress(request, scheduleResult, repairResult, diagnostics, constraints, cancellationToken));
        SolverDiagnostics.EndPhase(p5, 5);

        // ── 2026-12-02（K07 生产候选适配器，v2.8 §2.2）：P4/P5 汇总只作诊断正文 ──
        //   Off ⇒ 会话为 null ⇒ 不发任何 TraceNote。开启后也只追加一条 Info 痕迹。
        //   ⚠ `DomainSolveResult` 是 class（非 record）⇒ 不在此处复制，缓存到下方重组装时追加。
        SolveTraceNote? p45AdapterNote = constraints.K07AdapterSession is { Records: > 0 } p45Adapter
            ? new SolveTraceNote
            {
                Key = "(k07-adapter-p45)",
                ReasonCode = "K07_SLOT_ADAPTER_P4P5",
                Level = "Info",
                Message = "K07 生产候选适配器（P4/P5 受控启用，仅合成夹具验证）：" + p45Adapter.Summary()
                          + "。P4/P5 同样恒不跨窗；跨窗救援仍由 AllowCrossWindowSlot + CrossWindowSlotLocator 承担。"
                          + "未正式启用。"
            }
            : null;

        // 补充耗时统计
        var elapsed = (long)(DateTime.UtcNow - startTime).TotalMilliseconds;
        finalResult = new DomainSolveResult
        {
            Success = finalResult.Success,
            ErrorMessage = finalResult.ErrorMessage,
            IsRoughCut = finalResult.IsRoughCut,
            FinalTasks = finalResult.FinalTasks,
            AllocationShares = finalResult.AllocationShares,
            UnscheduledTasks = finalResult.UnscheduledTasks,
            PhysicalPeggingDrafts = finalResult.PhysicalPeggingDrafts,
            ExplanationFacts = finalResult.ExplanationFacts,
            // B.2：透传 Phase5 导出的求解过程追溯 —— 此前重组装漏拷，会静默丢弃 2号位 r13494 落地的 SolveTraceNotes 载体
            // 2026-12-02（v2.8 §2.2）：P4/P5 适配器开启时追加一条 Info（关闭时 `p45AdapterNote == null` ⇒ 逐字不变）。
            SolveTraceNotes = p45AdapterNote is null
                ? finalResult.SolveTraceNotes
                : (finalResult.SolveTraceNotes ?? Array.Empty<SolveTraceNote>())
                  .Append(p45AdapterNote).ToArray(),
            // §④⑤⑨：透传 Phase5 构建的 Demand 级时间事实 —— **同一类漏拷缺陷的第二次实例**（与上一行
            //   SolveTraceNotes 同因）：`PhaseFiveCompression.cs:210` 已由 `StageTimingNodeBuilder.Build`
            //   构建 `DemandCompletions`，但本重组装未拷贝 ⇒ `SolveAsync`（唯一端到端入口）返回的
            //   `DemandCompletions` **恒为空**，`DEMAND_COMPLETION_TIME_UNAVAILABLE` /
            //   `STAGE_TIMING_PATH_UNDETERMINED` 留痕所指的**时间事实载体被静默丢弃**。
            //   实测证据：`OperationPlanningModeContractTests.R2F_10` / `R2F_11` 整改前红（集合为空）。
            //   ⚠ 只补透传，不改任何取值语义；载体在 Core（2号位 落），值由 1号位 填。
            DemandCompletions = finalResult.DemandCompletions,
            Summary = new SolveSummary
            {
                TotalDrafts = finalResult.Summary.TotalDrafts,
                ScheduledCount = finalResult.Summary.ScheduledCount,
                UnscheduledCount = finalResult.Summary.UnscheduledCount,
                ElapsedMs = elapsed,
                IssueCount = finalResult.Summary.IssueCount,
                UsedRoughCut = finalResult.Summary.UsedRoughCut
            }
        };

        // ── A-6（2026-11-02）：需求口账三件套 ──
        //   2号位 2026-11-02 回执 §五.3 指出：我方 2026-10-25 认领的
        //   `DemandsReceived` / `DemandQtySum` / `DemandsWithLandedTask` 三个计数器**全仓零命中**。
        //   如实答：**是没落，不是改名**。此处补齐，取值一律从**本次求解的真实入参与最终结果**算。
        //   纯观测：不参与任何业务判定，不写 `DomainSolveResult`，不新增 ReasonCode。
        //   ⚠ 口径三处必须看清，否则会读错：
        //     ① `DemandsReceived` 按 `LogicalDemandKey` **去重**（同一需求重复下发只算一条）；
        //     ② `DemandQtySum` 是**需求侧净量**（`NetOutputQty`），不是已排量，也不是 Task 加工量；
        //     ③ `DemandsWithLandedTask` 只认 `SourceDraftId` 能归回**本次入参需求键**的 Task ——
        //        锁定任务（`SourceDraftId = 既有 Task.DraftId`）**不计入**，它不是需求。
        //   ⚠ 与 `Summary.TotalDrafts` 不可混读：后者是 **Task 条数**，不是需求条数。
        if (SolverDiagnostics.HasScope)
        {
            var demandKeys = new HashSet<string>(StringComparer.Ordinal);
            var qtySum = 0m;
            var demands = request.LogicalProductionDemands;
            if (demands is not null)
            {
                for (var i = 0; i < demands.Count; i++)
                {
                    var d = demands[i];
                    if (d is null) continue;
                    if (!demandKeys.Add(d.LogicalDemandKey ?? string.Empty)) continue;
                    qtySum += d.NetOutputQty;
                }
            }

            var landedKeys = new HashSet<string>(StringComparer.Ordinal);
            var tasks = finalResult.FinalTasks;
            if (tasks is not null)
            {
                for (var i = 0; i < tasks.Count; i++)
                {
                    var t = tasks[i];
                    if (t is null) continue;
                    // 只有能归回本次入参需求键的 Task 才算「需求落地」；锁定任务在此被自然排除。
                    if (demandKeys.Contains(t.SourceDraftId)) landedKeys.Add(t.SourceDraftId);
                }
            }

            SolverDiagnostics.SetDemandAccounting(demandKeys.Count, qtySum, landedKeys.Count);
        }

        return await Task.FromResult(finalResult);
    }
}