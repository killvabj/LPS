using System.Runtime.CompilerServices;
using System.Threading;
using LPS.APS.Core.Dto;
using LPS.APS.Shared.Models;

namespace LPS.APS.Scheduling.Solvers;

/// <summary>
/// Phase 4: 有界局部修复
/// 文档：《APS_V1_1号位有限产能排程开发实施包_v1.2_20260906_PI_Position执行起点上下文冻结对齐版.md》§六 Phase 4
///
/// 职责：
/// - 资源切换（在合格资源列表中尝试其他资源）
/// - 邻近时间槽（微调开始时间寻找空隙）
/// - 有限拆分（允许时拆成小批次）
/// - 局部重排（调整低优先级任务为高优先级让路）
/// </summary>
internal class PhaseFourLocalRepair
{
    /// <summary>
    /// 执行局部修复
    /// 文档：§六 Phase 4、§十一 Setup
    /// </summary>
    public RepairResult Repair(
        DomainSolveRequest request,
        InitialScheduleResult scheduleResult,
        DiagnosticsResult diagnostics,
        ConstraintContext constraints,
        CancellationToken cancellationToken = default)
    {
        var result = new RepairResult();

        // 构建已排程任务的资源占用图（P0-06修复：包含ExternalDomain ResourceBlocks）
        var resourceOccupancy = BuildResourceOccupancy(scheduleResult.ScheduledTasks, constraints);
        // 2026-11-16 取证（只读，`APS_P4_OVERLAP_DIAG=1` 才工作）：记 Phase4 入口的 Task 身份集合。
        PhaseFourOverlapDiag.CaptureEntry(scheduleResult.ScheduledTasks);

        // ═══════════════════════════════════════════════
        // P9完整实现：Candidate影响传播（§十三 Candidate局部重排）
        // ═══════════════════════════════════════════════
        // 0号位第8轮审核要求：
        // 1. 变化种子能关联已排任务（不只是未排程需求）
        // 2. 传播影响检测：任务变化 → 检查前后工序/同资源邻近/换型邻居/物料依赖
        // 3. 无真实变化时停止传播
        // 4. 固定不可移动约束：Execution/Firm/Frozen/Protection/外Domain阻挡
        // 5. Fallback兜底：局部修复超限 → 本Domain全部可移动任务重排

        // M5 第一批：Task 软目标（RunScope.TaskTargetOverrides）也触发传播修复——目标 Task 优先重排（软偏好贴近 TargetTime）。
        bool hasTaskTargets = request.RunScope?.TaskTargetOverrides is { Count: > 0 };
        // A 项（§69 明定的三个 Seed 之一）：资源变化（停机/加班/维修）也是传播起点——
        // 仅 ChangeSeedKeys/TaskTargetOverrides 无法承载「某资源可用性变了 → 其上已排 Task 需重评估」。
        // 口径（与 2号位 双向确认，见《白天候选配合事项 回执 v1.0》§一）：
        // ChangedResourceIds 只作传播起点，不得当事实源（§13.4）—— 不改变资源可用性判定，不新增机制。
        bool hasChangedResources = request.RunScope?.ChangedResourceIds is { Count: > 0 };
        if ((request.CandidateContext?.ChangeSeedKeys != null && request.CandidateContext.ChangeSeedKeys.Count > 0) || hasTaskTargets || hasChangedResources)
        {
            // Candidate模式：影响传播
            var propagationResult = RepairWithPropagation(request, scheduleResult, diagnostics, constraints, resourceOccupancy, cancellationToken);
            PhaseFourOverlapDiag.DumpExit("P4_EXIT_PROP", scheduleResult.ScheduledTasks, propagationResult.RepairedTasks);
            return propagationResult;
        }
        else
        {
            // Base/FULL模式：传统修复未排程需求
            var unschedResult = RepairUnscheduledDemands(request, scheduleResult, constraints, resourceOccupancy);
            PhaseFourOverlapDiag.DumpExit("P4_EXIT_UNSCHED", scheduleResult.ScheduledTasks, unschedResult.RepairedTasks);
            return unschedResult;
        }
    }

    /// <summary>
    /// Candidate模式：变化种子影响传播修复（P9完整实现）
    /// 文档：§十三 Candidate局部重排
    /// </summary>
    /// <summary>
    /// **稳定拓扑排序：子先父后**（2026-11-25，0号位 v1.5 §3.2 → H2 修复；
    /// 2026-11-29 主账 v1.21 §2 A1-拓扑 重写为稳定 Kahn）。
    ///
    /// <para>只按 `constraints.CrossMaterialParentToChildren` 调整相对次序，不在关系里的需求保持原顺序；
    /// 无父子关系的需求之间、以及**成环**后的剩余节点，均按原顺序追加 ⇒ 不丢需求、不死循环。</para>
    ///
    /// <para>为什么 r14516 的「每轮减计数」仍错（0号位 反例 P→{A,C}, C→B, B→D，输入 [P,C,B,A,D]）：
    /// 旧实现发射 A 后减 P 一次，下一轮又因 A 仍留在 <c>emitted</c> 里再减一次 ⇒ 「重复扣 A」把 P 从
    /// 2 直接减到 0，而 C 尚未发射，父件被提前发射，结果 [A,D,B,P,C] 违反「子先父后」。</para>
    ///
    /// <para>本实现用标准 Kahn：每个节点**只出队一次、只传播一次**（发射时把反向邻接的父件入度减 1），
    /// 入度 = 去重后、且存在于 <paramref name="original"/> 里的子件数；自边（parent==child）剔除；
    /// 不在本队列里的外部前置不计入入度。环/互等剩余节点尾部追加兜底，但**不视为合法拓扑**（由调用方按原顺序继续尝试）。</para>
    /// </summary>
    internal static List<string> OrderChildrenBeforeParents(
        List<string> original,
        ConstraintContext constraints)
    {
        var parentToChildren = constraints.CrossMaterialParentToChildren;
        if (parentToChildren.Count == 0)
        {
            return original;
        }

        var originalSet = new HashSet<string>(original, StringComparer.Ordinal);

        // 去重后的正向边（parent → distinct children）与反向邻接（child → distinct parents）。
        // 去重**只用于排序就绪计数**；原始 `CrossMaterialParentToChildren` 的多行/份额不动，由别处消费。
        var distinctChildren = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var reverseParents = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var kv in parentToChildren)
        {
            if (kv.Key is null || !originalSet.Contains(kv.Key)) continue;

            var children = kv.Value
                .Where(c => c is not null && originalSet.Contains(c) && !StringComparer.Ordinal.Equals(c, kv.Key))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (children.Count == 0) continue;

            distinctChildren[kv.Key] = children;
            foreach (var child in children)
            {
                if (!reverseParents.TryGetValue(child, out var parents))
                {
                    parents = new List<string>();
                    reverseParents[child] = parents;
                }
                if (!parents.Contains(kv.Key)) parents.Add(kv.Key);
            }
        }

        // 入度 = 每个父件还剩下多少个未发射的子件。
        var remainingChildren = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var key in original) remainingChildren[key] = 0;
        foreach (var kv in distinctChildren)
        {
            remainingChildren[kv.Key] = kv.Value.Count;
        }

        var result = new List<string>(original.Count);
        var emitted = new HashSet<string>(StringComparer.Ordinal);
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var key in original)
            {
                if (emitted.Contains(key)) continue;
                if (remainingChildren[key] > 0) continue;   // 还有未发射的子件 ⇒ 父件先等

                result.Add(key);
                emitted.Add(key);
                changed = true;

                // 只传播一次：把「把 key 当子件的父件」入度各减 1。
                if (reverseParents.TryGetValue(key, out var parents))
                {
                    foreach (var parent in parents)
                    {
                        if (remainingChildren.TryGetValue(parent, out var cnt) && cnt > 0)
                        {
                            remainingChildren[parent] = cnt - 1;
                        }
                    }
                }
            }
        }

        // 环 / 互等：剩余节点按原顺序追加（保证不丢；不视为合法拓扑）。
        foreach (var key in original)
        {
            if (!emitted.Contains(key)) result.Add(key);
        }

        return result;
    }

    private RepairResult RepairWithPropagation(
        DomainSolveRequest request,
        InitialScheduleResult scheduleResult,
        DiagnosticsResult diagnostics,
        ConstraintContext constraints,
        Dictionary<int, List<TimeWindow>> resourceOccupancy,
        CancellationToken cancellationToken = default)
    {
        var result = new RepairResult();

        // R08 §二.3：插入后邻接校验用的「后继 Task」索引（懒建，代价只在首次查询）。
        //   本路径会**原地替换** `scheduleResult.ScheduledTasks` 里的 Task ⇒ 排序键可能失效，替换处须 `Invalidate()`。
        var successorLookup = new SuccessorLookup(scheduleResult.ScheduledTasks);
        // 0号位 v1.47 §4.1：按需求×批的 Task 索引，跨需求复用（原每需求一次全域扫描）。
        var demandBatchIndex = new DemandBatchIndex(scheduleResult.ScheduledTasks);
        // 2026-12-04（K06-3）：真实份额索引（TaskId → ATS），供必要数量阈值下界使用；缺失即回落并留痕。
        var k06SharesByTask = BuildK06ShareIndex(scheduleResult, request);
        var k06FloorFallbackReported = new HashSet<string>(StringComparer.Ordinal);

        // 1. 识别受ChangeSeed直接影响的任务和需求
        var affectedTasks = new HashSet<string>(); // FinalDraftId
        var affectedDemands = new HashSet<string>(); // LogicalDemandKey

        foreach (var seedKey in request.CandidateContext?.ChangeSeedKeys ?? Array.Empty<string>())
        {
            // 关联已排任务：按DemandKey/AllocationSequence找到对应的已排Task
            foreach (var task in scheduleResult.ScheduledTasks)
            {
                var demand = request.LogicalProductionDemands
                    .FirstOrDefault(d => d.LogicalDemandKey == task.SourceDraftId);

                if (demand != null &&
                    (demand.DemandKey == seedKey ||
                     demand.AllocationSequence.ToString() == seedKey ||
                     demand.LogicalDemandKey == seedKey))
                {
                    affectedTasks.Add(task.FinalDraftId);
                }
            }

            // 关联未排需求
            var matchedDemands = request.LogicalProductionDemands
                .Where(d => scheduleResult.UnscheduledDemandKeys.Contains(d.LogicalDemandKey) &&
                           (d.DemandKey == seedKey ||
                            d.AllocationSequence.ToString() == seedKey ||
                            d.LogicalDemandKey == seedKey))
                .Select(d => d.LogicalDemandKey);

            foreach (var key in matchedDemands)
            {
                affectedDemands.Add(key);
            }
        }

        // M5 第一批：Task 软目标 → 目标 Task 进影响集（传播优先处理，软偏好贴近 TargetTime；
        // 匹配键 (DraftId=SourceDraftId, OperationCode)）。
        //
        // ⛔ 「未达 TargetTime 的决策说明」产出点**此处暂不落码**（2026-09-28 复核后确认），三个前置未满足：
        //   ① 载体虽已落（2号位 r13494 `DomainSolveResult.SolveTraceNotes`），但 1号位 2026-09-24
        //      《白天候选配合事项 回执 v1.1》§2.3/§2.4 已向 2号位 提请 3 项并声明「三小项一并明确后…同批落两处产出点」：
        //      `ReasonCode` 位是否改名（撞域，1号位 倾向改名）/ `Level` 取值域 / `Key` 语义（失踪键 vs 产出点标识）。**2号位 尚未答复**。
        //   ② 「未达」判定口径在契约中**不存在**：`TaskTargetOverride`（DomainSolveRequest.cs:311）仅定义
        //      「(DraftId, OperationCode) → TargetTime」，未规定 TargetTime 对应 PlannedStartTime 还是 PlannedEndTime，
        //      亦无容差定义。自创即违反「要求 1号位 按某键判定时该键必须是契约既有字段」通则 → 投结论不投判据。
        //   ③ 产出点位置须在 Phase5 之后：Phase5 `CompactGaps`/`OptimizeSetupSequences` 会继续移动与重排序 Task，
        //      在 Phase4 记录「未达」会立即过时。
        //   ⇒ 三项齐备后，落点应在 PhaseFiveCompression 压实与序列优化之后、导出 `SolveTraceNotes` 之前。
        if (request.RunScope?.TaskTargetOverrides != null)
        {
            foreach (var target in request.RunScope.TaskTargetOverrides)
            {
                // ⚠ 键域说明（0号位 2026-09-29 §5.3 后复核）：契约 `TaskTargetOverride` 的键就是
                //   **(DraftId, OperationCode)**，契约内**没有 StageCode** ⇒ 1号位不得自行加维
                //   （通则：按某键判定时该键必须是契约既有字段；否则投结论不投判据）。
                //   同码跨 Stage 时会多收另一 Stage 的同名 Task ⇒ 影响集**偏大**（方向保守：只扩大重排范围，
                //   不会漏收、不产生错误计划）；代价是可能更早触及 §13.4 的 30% 警戒线而走 Fallback。
                //   若后续要精确化，须由 2号位 在契约层补 StageCode，不在 1号位 自决。
                foreach (var task in scheduleResult.ScheduledTasks.Where(t =>
                             t.SourceDraftId == target.DraftId && t.OperationCode == target.OperationCode))
                {
                    affectedTasks.Add(task.FinalDraftId);
                }
            }
        }

        // A 项（§69 明定的 Seed 之一）：ChangedResourceIds → 该资源上的已排 Task 进影响集。
        // 匹配键：RunScope.ChangedResourceIds（int，与 ResourceDefinition.ResourceId 同域，2号位 原样透传）
        //         ↔ FinalTaskDraft.ResourceId（int?，非资源工序 UNCONSTRAINED/WAIT_ONLY 为 NULL，自然不命中）。
        // ⚠ 规模提示：资源维度的影响集 = 该资源上「全部」已排 Task，单点即可能逼近 §13.4 的 30% 警戒线
        //   （maxAffectedTasks）→ 超线走既有 Fallback（本 Domain 可移动任务全量重排）；
        //   代价是性能而非正确性，已在《06 拆批两域自检与优化性拆批成本缺口》§六 登记（与实施包 §19 同源风险）。
        if (request.RunScope?.ChangedResourceIds is { Count: > 0 } changedResourceIds)
        {
            var changedResourceIdSet = new HashSet<int>(changedResourceIds);
            foreach (var task in scheduleResult.ScheduledTasks)
            {
                if (task.ResourceId is int taskResourceId && changedResourceIdSet.Contains(taskResourceId))
                {
                    affectedTasks.Add(task.FinalDraftId);
                }
            }
        }

        // 2. 传播Guardrail（文档§十三 13.4）
        // 第8轮P0-02修复：30%是警戒线而非硬截断，修复小规模场景Bug
        // P1-02：轮数/警戒线改读冻结参数（B 组整块透传，零行为变化：默认 10 / 30%）
        int maxPropagationRounds = request.StrategySnapshot.Parameters.MaxPropagationRounds;
        decimal maxAffectedRatio = request.StrategySnapshot.Parameters.ImpactedTaskWarningPercent / 100m; // 30%警戒线
        int totalScheduledTasks = scheduleResult.ScheduledTasks.Count;

        // 修复小规模场景Bug：至少允许1个任务受影响，避免0阈值导致传播无法进入
        int maxAffectedTasks = Math.Max(1, (int)(totalScheduledTasks * maxAffectedRatio));

        bool shouldTriggerFallback = false; // 超警戒线标志

        // R11（2026-10-29）：`WarnOnlyOnMaxImpacted` 接线。
        //   冻结语义（`FrozenStrategySnapshot.cs:375-376` 逐字）：
        //   「红线（清单 35）：MaxImpactedOrders 超阈值**仅 Warning + 人工确认**，不得停止传播返回伪可行结果」。
        //   · true（默认）⇒ 超阈值**只留 Warning，不中断传播、不提前改道 Fallback**；轮次耗尽仍按 `MaxPropagationRounds` 兜底。
        //   · false ⇒ 保持整改前行为（超阈值即置 Fallback 标志并退出传播）。
        //   两种取值都不会「把半修的盘当可行交出去」：true 走完传播再看轮次，false 走全量重排，产出都是硬合法排程。
        bool warnOnlyOnMaxImpacted = request.StrategySnapshot.CandidateGuardrail.WarnOnlyOnMaxImpacted;

        // 3. 传播循环：识别受影响任务，做最小修改，只在真实变化时继续传播
        var propagationRound = 0;
        var taskSnapshots = new Dictionary<string, TaskSnapshot>(); // FinalDraftId -> 快照
        var immovableTasks = IdentifyImmovableTasks(request, scheduleResult.ScheduledTasks);

        // 锚点（Anchor）不可移动：ExecutionConstraints 标记的 Task 不进影响集——它们是「保持原位的真实约束」，
        // 既不重排也不参与传播（与 Phase5 压实跳过 immovable 的处置一致）。
        // 修复背景：初始集原未排除锚点，导致「既是锚点又是变化种子」的 Task 会被 relocation 主循环搬走
        //           （该主循环只排连带牺牲者，不查 immovableTasks 自身）。
        // 注：IdentifyImmovableTasks 只认 request.ExecutionConstraints；当前生产侧该字段恒空
        //     （`PeggingOrchestrator.cs:403-406`「当前锚点机制未建……故预留为空」+ `ExecutionConstraints =
        //     Array.Empty<ExecutionConstraint>()`；2026-10-12 更正：原引 `:210` 已漂移成 catch 块），
        //     本保护在锚点通道接通后生效。
        affectedTasks.ExceptWith(immovableTasks);

        // 初始化所有已排任务的快照
        foreach (var task in scheduleResult.ScheduledTasks)
        {
            taskSnapshots[task.FinalDraftId] = new TaskSnapshot
            {
                ResourceId = task.ResourceId,
                PlannedStartTime = task.PlannedStartTime,
                PlannedEndTime = task.PlannedEndTime,
                Quantity = task.Quantity
            };
        }

        // 第8轮P0-02修复：传播循环改为内部检测警戒，不作为while硬条件
        // 传播循环：只要未超轮次且有新受影响任务，就继续传播
        var currentRoundAffected = new HashSet<string>(affectedTasks);

        while (propagationRound < maxPropagationRounds)
        {
            propagationRound++;

            // 检查警戒线：受影响任务超过30%
            if (affectedTasks.Count > maxAffectedTasks)
            {
                // R11：超警戒线**必须留痕**（旧实现是静默置标志）—— 这是「人工确认」的唯一依据。
                constraints.TraceNotes.Add(new SolveTraceNote
                {
                    Key = "PHASE4_PROPAGATION",
                    ReasonCode = "PHASE4_PROPAGATION_THRESHOLD_BREACH",
                    Message = $"传播第 {propagationRound} 轮受影响 Task {affectedTasks.Count} 个，"
                              + $"超警戒阈值 {maxAffectedTasks} 个"
                              + $"（`ImpactedTaskWarningPercent={request.StrategySnapshot.Parameters.ImpactedTaskWarningPercent}%`，"
                              + $"已排 Task {totalScheduledTasks} 个）；处置："
                              + (warnOnlyOnMaxImpacted
                                  ? "仅 Warning 并继续传播（`WarnOnlyOnMaxImpacted=true`），轮次上限仍为 "
                                    + $"`MaxPropagationRounds={maxPropagationRounds}`。"
                                  : "中断传播并走本 Domain 全量重排 Fallback（`WarnOnlyOnMaxImpacted=false`）。"),
                    Level = "Warning"
                });

                if (!warnOnlyOnMaxImpacted)
                {
                    shouldTriggerFallback = true;
                    break; // 超警戒，退出传播，进入Fallback
                }
                // warnOnlyOnMaxImpacted=true：不中断，继续下一轮；只是每轮都留一条 Warning。
            }

            var nextRoundAffected = new HashSet<string>();

            // 热点计时（0号位 2026-10-08 §九）：传播循环整体（含其内部全表扫描）。
            long swPropagation = SolverDiagnostics.HotspotStart();

            // 第9轮P0-02.1修复：先尝试重排受影响Task，让它们真实变化
            foreach (var affectedTaskId in currentRoundAffected)
            {
                // 性能计数（0号位 2026-10-08《未命名的Markdown文件 (2)(1).md》§九「Phase4 传播 Task 数」）：
                //   传播循环**实际访问**（含 `ScheduledTasks.FirstOrDefault` 全表扫描，见 §7.4）的 Task 次数。
                SolverDiagnostics.CountPhase4PropagatedTask();

                var task = scheduleResult.ScheduledTasks.FirstOrDefault(t => t.FinalDraftId == affectedTaskId);
                if (task == null) continue;

                // 核心修复：真正重新安排Task位置
                // P0-02修复：Task占用从Setup开始（与BuildResourceOccupancy口径一致），移除时也要算上Setup
                var taskSetup = TimeSpan.FromMinutes((double)task.SetupTime);
                var taskOccupancyStart = task.PlannedStartTime - taskSetup;

                // 1. 从resourceOccupancy中移除当前Task占用（非资源 Task ResourceId=NULL，无占用，跳过）
                if (task.ResourceId is int rid)
                {
                    if (resourceOccupancy.TryGetValue(rid, out var occupiedWindows))
                    {
                        occupiedWindows.RemoveAll(w =>
                            w.Start == taskOccupancyStart && w.End == task.PlannedEndTime);
                    }
                    // item1 接线（阶段二）：产品时间线同步摘除，移动/保持后按最终位置重新登记
                    constraints.ProductTimeline.Remove(rid, task.PlannedEndTime, task.MaterialId);
                }

                // 2. 计算该Task的工序约束时间窗
                var demand = request.LogicalProductionDemands
                    .FirstOrDefault(d => d.LogicalDemandKey == task.SourceDraftId);

                // item1 接线（阶段二）：默认 floor 用占用起点（含 Setup）而非加工起点——
                // 旧口径（加工起点当占用 floor）会让槽查找系统性晚 Setup 量，传播每轮向后漂移直至轮次耗尽。
                // 前序约束（predEnd+lag）是加工口径，直接作占用 floor 属保守收紧（proc ≥ predEnd+lag+setup），
                // 永不违反硬约束；精确的 occ floor = procFloor - setupEstimate 留待夜间 FULL 精细化。
                DateTime earliestStart = taskOccupancyStart; // 默认保持原位置（占用口径）
                // P0-02修复：latestEnd 不再默认等于原结束时间（那会人为锁死Task位置），
                // 改为 DateTime.MaxValue，仅由后继约束（如有）收紧。
                DateTime latestEnd = DateTime.MaxValue;

                if (demand != null)
                {
                    // Path-aware 解析（0号位 2026-10-07 裁决 Q-3）：按**任务自身** (RouteCode, PathId) 取图，不串 Path。
                    if (constraints.TryGetRoutingGraph(task.MaterialId, task.RouteCode, task.PathId, out var graph))
                    {
                        // 0号位 2026-09-29 裁决 §5.3：节点身份 = (StageCode, OperationCode)。
                        // 同码跨 Stage 时若只按 OperationCode 匹配，会把另一 Stage 的同名工序误认为前驱/后继。
                        var taskNodeKey = OperationNodeKey.Of(task.StageCode, task.OperationCode);

                        // 检查前驱约束：必须在所有前驱完成后开始
                        if (graph.Dependencies.TryGetValue(taskNodeKey, out var predecessors))
                        {
                            foreach (var pred in predecessors)
                            {
                                var predecessorTask = scheduleResult.ScheduledTasks
                                    .FirstOrDefault(t => t.SourceDraftId == task.SourceDraftId &&
                                                        t.StageCode == pred.From.StageCode &&
                                                        t.OperationCode == pred.From.OperationCode);
                                if (predecessorTask != null)
                                {
                                    var predEnd = predecessorTask.PlannedEndTime.AddMinutes((double)pred.LagTime);

                                    // R09-③（2026-10-29）：跨 Stage 时「中间无 Routing Stage」的提前期也要算进下界，
                                    //   否则 Phase4 重排会把 Phase2 让出来的那段时间压回去。
                                    predEnd = RoutelessLeadTimePolicy.Advance(
                                        request, constraints, demand, pred.From.StageCode, task.StageCode, predEnd);

                                    if (predEnd > earliestStart)
                                    {
                                        earliestStart = predEnd;
                                    }
                                }
                            }
                        }

                        // 检查后继约束：必须在所有后继开始前完成
                        var successors = graph.Dependencies
                            .Where(kvp => kvp.Value.Any(dep => dep.From == taskNodeKey))
                            .SelectMany(kvp => kvp.Value.Where(dep => dep.From == taskNodeKey)
                                .Select(dep => new { ToNode = kvp.Key, LagMinutes = dep.LagTime }));

                        foreach (var succ in successors)
                        {
                            var successorTask = scheduleResult.ScheduledTasks
                                .FirstOrDefault(t => t.SourceDraftId == task.SourceDraftId &&
                                                    t.StageCode == succ.ToNode.StageCode &&
                                                    t.OperationCode == succ.ToNode.OperationCode);
                            if (successorTask != null)
                            {
                                var succStart = successorTask.PlannedStartTime.AddMinutes(-(double)succ.LagMinutes);

                                // R09-③（2026-10-29）：上界方向同样要让出中间提前期。
                                succStart = RoutelessLeadTimePolicy.Retreat(
                                    request, constraints, demand, task.StageCode, succ.ToNode.StageCode, succStart);

                                if (succStart < latestEnd)
                                {
                                    latestEnd = succStart;
                                }
                            }
                        }
                    }
                }

                // 3. P0-02修复 + item1 接线（阶段二）：日历感知 + 动态 Setup 规则查找（含Setup占用）。
                // 移动后的 Task 以新位置前产品重解析 Setup（v1.2 §11.1：移动必须重算受影响邻接），
                // 不再读 RoutingOperation.SetupTime（§1.2/§20.3 废止）。
                // ── Duration-1 收尾（2026-10-26）：这里要的是**有效加工**，不是墙钟跨度 ──
                //   单窗下两者逐位相等（`End − Start` 恒等于 `TimeSpan.FromMinutes(adjustedDuration)`，
                //   由 Phase2 正/倒排、拆批、合批、非资源各拼法保证）⇒ **今日零行为变化**；
                //   跨窗一落（PV195）`End − Start` 会多算中断段 ⇒ 槽长虚胖、把需求白挤到后面，故必须改走字段。
                //   `null` ＝ 锁定继承 Task（MES 既成事实，无有效加工可算）⇒ 回落原算式，保持锚点原口径。
                var duration = task.EffectiveProcessMinutes is decimal taskEffectiveProcess
                    ? TimeSpan.FromMinutes((double)taskEffectiveProcess)
                    : task.PlannedEndTime - task.PlannedStartTime;

                // 非资源 Task（ResourceId=NULL）不占资源、无槽可找 → 跳过重排（found=null，走"保持原位置"分支）
                // Setup 键域含生产部门（0号位 R07R08 v1.1 第 3 条）：FinalTaskDraft 只有 StageCode、
                //   无部门 ⇒ 按「物料 + Stage」反查（与部门锁定同源）；查不到 ⇒ null ⇒ 解析判 SourceUnavailable。
                var taskDept = SetupOptimizer.LookupDepartment(
                    constraints.DepartmentByMaterialStage, task.MaterialId, task.StageCode);

                var found = task.ResourceId is int ridSlot
                    ? SetupOptimizer.FindSlotWithDynamicSetup(
                        earliestStart, duration, ridSlot, task.OperationCode, taskDept, task.StageCode, task.MaterialId,
                        constraints.ProductTimeline, constraints.SetupExactRules, constraints.SetupDefaultRules,
                        (f, total) => FindForwardSlot(f, total, ridSlot, constraints, resourceOccupancy, request.PlanningEnd))
                    : ((TimeWindow Slot, decimal SetupMinutes, SetupOptimizer.SetupResolution Resolution)?)null;

                bool foundSlot = found.HasValue && found.Value.Slot.End <= latestEnd;
                decimal newSetupMinutes = foundSlot ? found!.Value.SetupMinutes : task.SetupTime;
                var newSetup = TimeSpan.FromMinutes((double)newSetupMinutes);
                DateTime newStart = foundSlot ? found!.Value.Slot.Start + newSetup : task.PlannedStartTime;
                DateTime newEnd = foundSlot ? found!.Value.Slot.End : task.PlannedEndTime;
                // SetupSource 填充：新位置以新解析命中类型更新；无新槽时保留原来源（2号位 原样落库）
                string? newSetupSource = foundSlot
                    ? SetupOptimizer.SetupOutcomeToSource(found!.Value.Resolution.Outcome)
                    : task.SetupSource;

                // 4. 如果找到新位置且与原位置不同（或 Setup 解析值变化），创建新FinalTaskDraft替换
                if (foundSlot && (newStart != task.PlannedStartTime || newEnd != task.PlannedEndTime || newSetupMinutes != task.SetupTime))
                {
                    // 创建新FinalTaskDraft对象（init-only属性需要重新构造）
                    var updatedTask = new FinalTaskDraft
                    {
                        FinalDraftId = task.FinalDraftId,
                        SourceDraftId = task.SourceDraftId,
                        MaterialId = task.MaterialId,
                        FactoryId = task.FactoryId,
                        StageCode = task.StageCode,
                        OperationCode = task.OperationCode,
                        OperationSeq = task.OperationSeq,   // P1-05顺手修复：此前重建漏拷贝 OperationSeq（init-only 默认归零）
                        TaskType = task.TaskType,
                        ResourceId = task.ResourceId,
                        ResourceCode = task.ResourceCode,
                        RouteCode = task.RouteCode,
                        PathId = task.PathId,
                        Quantity = task.Quantity,
                        PlannedProcessQty = task.PlannedProcessQty,
                        UOM = task.UOM,
                        PlannedStartTime = newStart,  // 新位置
                        PlannedEndTime = newEnd,      // 新位置
                        // Duration-1（**最易漏的一类**）：本处是「从已有 task 拷贝」，不是新算。
                        //   漏拷 ⇒ null ⇒ 单窗下回落值（End−Start）恰好等于真值 ⇒ 测试全绿、只有跨窗才炸。
                        //   有效加工是不变量：换位置/重算 Setup 都不改它 ⇒ **原样前推**。
                        EffectiveProcessMinutes = task.EffectiveProcessMinutes,
                        SetupTime = newSetupMinutes,  // item1 接线：新位置规则解析值（§11.1 移动重算）
                        SetupSource = newSetupSource, // SetupSource 填充：新位置命中类型 / 保留原来源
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

                    // 在scheduleResult中替换原Task
                    var taskIndex = scheduleResult.ScheduledTasks.IndexOf(task);
                    if (taskIndex >= 0)
                    {
                        scheduleResult.ScheduledTasks[taskIndex] = updatedTask;
                        // R08 §二.3：Task 被原地替换 ⇒ 后继索引的排序键（PlannedStartTime − SetupTime）可能变了
                        successorLookup.Invalidate();
                        // 同一 Task 被替换 ⇒ 其 (SourceDraftId, ExecutionBatchDraftKey, 量/时间) 可能变，
                        //   按需求×批的索引必须同步失效，否则后续需求会拿到过期的批次归属。
                        demandBatchIndex.Invalidate();
                    }

                    // 5. 更新resourceOccupancy（P0-02：占用窗口含Setup；found.Slot 即 [newStart-Setup, newEnd]）
                    // 非资源 Task（ResourceId=NULL）不占资源，跳过占用登记。
                    if (task.ResourceId is int ridRep)
                    {
                        if (!resourceOccupancy.ContainsKey(ridRep))
                        {
                            resourceOccupancy[ridRep] = new List<TimeWindow>();
                        }
                        AddOccupancyWindowSorted(resourceOccupancy, ridRep, found!.Value.Slot);
                        constraints.ProductTimeline.Place(ridRep, newEnd, task.MaterialId);
                    }
                }
                else
                {
                    // 位置未变或无可行槽：原样加回 resourceOccupancy + 产品时间线。
                    // （item1 接线顺手修复：旧代码「找不到槽」时占用不加回，形成伪空洞 → 后续 Task 可能与其重叠。）
                    if (task.ResourceId is int ridKeep)
                    {
                        if (!resourceOccupancy.ContainsKey(ridKeep))
                        {
                            resourceOccupancy[ridKeep] = new List<TimeWindow>();
                        }
                        // P0-02修复：占用窗口含Setup
                        AddOccupancyWindowSorted(resourceOccupancy, ridKeep, new TimeWindow(taskOccupancyStart, task.PlannedEndTime));
                        constraints.ProductTimeline.Place(ridKeep, task.PlannedEndTime, task.MaterialId);
                    }
                }


                // 检查1: 工艺前后工序依赖
                // 找到该任务对应的Demand和Routing
                var taskDemand = request.LogicalProductionDemands
                    .FirstOrDefault(d => d.LogicalDemandKey == task.SourceDraftId);
                if (taskDemand != null)
                {
                    // Path-aware 解析（0号位 2026-10-07 裁决 Q-3）：按**任务自身** (RouteCode, PathId) 取图，不串 Path。
                    if (constraints.TryGetRoutingGraph(task.MaterialId, task.RouteCode, task.PathId, out var graph))
                    {
                        // 0号位 2026-09-29 裁决 §5.3：节点身份 = (StageCode, OperationCode)
                        var taskNodeKey = OperationNodeKey.Of(task.StageCode, task.OperationCode);

                        // 1.1 前序传播：找当前工序的前驱
                        if (graph.Dependencies.TryGetValue(taskNodeKey, out var predecessors))
                        {
                            foreach (var pred in predecessors)
                            {
                                var predecessorTask = scheduleResult.ScheduledTasks
                                    .FirstOrDefault(t => t.SourceDraftId == task.SourceDraftId &&
                                                        t.StageCode == pred.From.StageCode &&
                                                        t.OperationCode == pred.From.OperationCode);
                                if (predecessorTask != null && !immovableTasks.Contains(predecessorTask.FinalDraftId))
                                {
                                    nextRoundAffected.Add(predecessorTask.FinalDraftId);
                                }
                            }
                        }

                        // 1.2 后序传播：找到以当前节点作为 From 的所有后继
                        var successors = graph.Dependencies
                            .Where(kvp => kvp.Value.Any(dep => dep.From == taskNodeKey))
                            .SelectMany(kvp => scheduleResult.ScheduledTasks
                                .Where(t => t.SourceDraftId == task.SourceDraftId &&
                                           t.StageCode == kvp.Key.StageCode &&
                                           t.OperationCode == kvp.Key.OperationCode &&
                                           !immovableTasks.Contains(t.FinalDraftId)));

                        foreach (var successorTask in successors)
                        {
                            nextRoundAffected.Add(successorTask.FinalDraftId);
                        }
                    }
                }

                // 检查2: 同资源时间轴邻近任务冲突
                var sameResourceTasks = scheduleResult.ScheduledTasks
                    .Where(t => t.ResourceId == task.ResourceId &&
                               t.FinalDraftId != affectedTaskId &&
                               !immovableTasks.Contains(t.FinalDraftId))
                    .ToList();

                foreach (var neighbor in sameResourceTasks)
                {
                    // 时间窗重叠检测
                    if (!(task.PlannedEndTime <= neighbor.PlannedStartTime ||
                          task.PlannedStartTime >= neighbor.PlannedEndTime))
                    {
                        nextRoundAffected.Add(neighbor.FinalDraftId);
                    }
                }

                // 检查3: Setup换型邻居传播（P0-02.3完整实现）
                // 当Task被重排到新位置时，需要检查：
                // - 原位置的前驱/后继（Setup邻居发生变化）
                // - 新位置的前驱/后继（需要重新计算Setup时间）
                if (taskSnapshots.TryGetValue(affectedTaskId, out var taskSnapshot))
                {
                    var currentTask = scheduleResult.ScheduledTasks.FirstOrDefault(t => t.FinalDraftId == affectedTaskId);
                    if (currentTask != null && currentTask.ResourceId == taskSnapshot.ResourceId)
                    {
                        // 如果Task在同一资源上移动了时间位置
                        if (currentTask.PlannedStartTime != taskSnapshot.PlannedStartTime)
                        {
                            var sameResourceNeighbors = scheduleResult.ScheduledTasks
                                .Where(t => t.ResourceId == currentTask.ResourceId &&
                                           t.FinalDraftId != affectedTaskId &&
                                           !immovableTasks.Contains(t.FinalDraftId))
                                .OrderBy(t => t.PlannedStartTime)
                                .ToList();

                            // 找到原时间位置的邻居
                            var oldPredecessor = sameResourceNeighbors
                                .LastOrDefault(t => t.PlannedEndTime <= taskSnapshot.PlannedStartTime);
                            var oldSuccessor = sameResourceNeighbors
                                .FirstOrDefault(t => t.PlannedStartTime >= taskSnapshot.PlannedEndTime);

                            // 找到新时间位置的邻居
                            var newPredecessor = sameResourceNeighbors
                                .LastOrDefault(t => t.PlannedEndTime <= currentTask.PlannedStartTime);
                            var newSuccessor = sameResourceNeighbors
                                .FirstOrDefault(t => t.PlannedStartTime >= currentTask.PlannedEndTime);

                            // 原邻居和新邻居的Setup时间可能需要重新计算
                            if (oldPredecessor != null && oldPredecessor.FinalDraftId != newPredecessor?.FinalDraftId)
                                nextRoundAffected.Add(oldPredecessor.FinalDraftId);
                            if (oldSuccessor != null && oldSuccessor.FinalDraftId != newSuccessor?.FinalDraftId)
                                nextRoundAffected.Add(oldSuccessor.FinalDraftId);
                            if (newPredecessor != null && newPredecessor.FinalDraftId != oldPredecessor?.FinalDraftId)
                                nextRoundAffected.Add(newPredecessor.FinalDraftId);
                            if (newSuccessor != null && newSuccessor.FinalDraftId != oldSuccessor?.FinalDraftId)
                                nextRoundAffected.Add(newSuccessor.FinalDraftId);
                        }
                    }
                }

                // 检查4: 物料Quantity-Time消费者传播（P0-02.4完整实现）
                // 当Task产出时间或数量变化，消费该物料的后续Task可能受影响
                var currentTaskForMaterial = scheduleResult.ScheduledTasks.FirstOrDefault(t => t.FinalDraftId == affectedTaskId);
                if (currentTaskForMaterial != null)
                {
                    // 找到所有可能消费该Task产出物料的后续Task
                    // 通过StageExecutionBatchDraftKey关联同一批次的后续工序
                    var materialConsumers = scheduleResult.ScheduledTasks
                        .Where(t => t.SourceDraftId == currentTaskForMaterial.SourceDraftId &&
                                   t.MaterialId == currentTaskForMaterial.MaterialId &&
                                   t.FinalDraftId != affectedTaskId &&
                                   !immovableTasks.Contains(t.FinalDraftId))
                        .ToList();

                    // 如果是同一物料的后续工序，且时间上有依赖关系
                    foreach (var consumer in materialConsumers)
                    {
                        // 检查是否存在工艺依赖关系
                        // Path-aware 解析（0号位 2026-10-07 裁决 Q-3）：按**任务自身** (RouteCode, PathId) 取图，不串 Path。
                        if (constraints.TryGetRoutingGraph(
                                currentTaskForMaterial.MaterialId,
                                currentTaskForMaterial.RouteCode,
                                currentTaskForMaterial.PathId,
                                out var materialGraph))
                        {
                            // 检查consumer是否依赖当前Task的工序
                            // 0号位 2026-09-29 裁决 §5.3：节点身份 = (StageCode, OperationCode)
                            var consumerNodeKey = OperationNodeKey.Of(consumer.StageCode, consumer.OperationCode);
                            var currentTaskNodeKey = OperationNodeKey.Of(
                                currentTaskForMaterial.StageCode, currentTaskForMaterial.OperationCode);

                            if (materialGraph.Dependencies.TryGetValue(consumerNodeKey, out var consumerPreds))
                            {
                                if (consumerPreds.Any(dep => dep.From == currentTaskNodeKey))
                                {
                                    nextRoundAffected.Add(consumer.FinalDraftId);
                                }
                            }
                        }
                    }
                }
            }

            // 第8轮P0-02.2修复：TaskSnapshot前后比较，只在真实变化时继续传播
            var hasRealChanges = false;
            foreach (var taskId in nextRoundAffected)
            {
                var task = scheduleResult.ScheduledTasks.FirstOrDefault(t => t.FinalDraftId == taskId);
                if (task == null) continue;

                if (taskSnapshots.TryGetValue(taskId, out var oldSnapshot))
                {
                    // 比较Resource/Start/End/Qty是否真实变化
                    if (task.ResourceId != oldSnapshot.ResourceId ||
                        task.PlannedStartTime != oldSnapshot.PlannedStartTime ||
                        task.PlannedEndTime != oldSnapshot.PlannedEndTime ||
                        task.Quantity != oldSnapshot.Quantity)
                    {
                        hasRealChanges = true;

                        // 更新快照
                        taskSnapshots[taskId] = new TaskSnapshot
                        {
                            ResourceId = task.ResourceId,
                            PlannedStartTime = task.PlannedStartTime,
                            PlannedEndTime = task.PlannedEndTime,
                            Quantity = task.Quantity
                        };
                    }
                }
            }

            // 无真实变化时停止传播
            if (!hasRealChanges || nextRoundAffected.Count == 0)
            {
                SolverDiagnostics.HotspotEnd(swPropagation, SolverDiagnostics.Hotspot.Phase4Propagation);
                break;
            }

            // 第8轮P0-02.3修复：immovableTasks限制移动
            // 已在上面检查时过滤掉不可移动任务

            // 将下一轮受影响任务加入总集合
            foreach (var taskId in nextRoundAffected)
            {
                affectedTasks.Add(taskId);
            }

            currentRoundAffected = nextRoundAffected;
            SolverDiagnostics.HotspotEnd(swPropagation, SolverDiagnostics.Hotspot.Phase4Propagation);
        }

        // 第9轮P0-03.1修复：轮次耗尽时自动触发Fallback
        if (propagationRound >= maxPropagationRounds)
        {
            shouldTriggerFallback = true;
        }

        // 4. 第9轮P0-03修复：Fallback兜底 - 调用同一Solver对本Domain全部可移动任务重排
        // R11：`WarnOnlyOnMaxImpacted=false` 时超阈值才改道 Fallback；默认(true)只留 Warning。
        if (shouldTriggerFallback || (!warnOnlyOnMaxImpacted && affectedTasks.Count > maxAffectedTasks))
        {
            // 构建Fallback重排请求：Phase2 Schedule 会重新继承所有 LockedTasks（原地保留不可移动部分）
            var fallbackScheduler = new PhaseTwoInitialScheduler();
            var fallbackResult = fallbackScheduler.Schedule(request, constraints);

            // P0-03修复：Fallback结果直接替换语义，避免同一批Task进入 final set 两次。
            // fallbackResult.ScheduledTasks 已含 LockedTasks 继承（Phase2 Schedule 内部处理），
            // 因此无需再手动保留 immovableTasks；result.RepairedTasks 保持为空，
            // Phase5 只合并 scheduleResult.ScheduledTasks 一次。
            scheduleResult.ScheduledTasks = fallbackResult.ScheduledTasks;
            scheduleResult.UnscheduledDemandKeys = fallbackResult.UnscheduledDemandKeys;
            scheduleResult.AllocationTaskShare = fallbackResult.AllocationTaskShare;

            return result;
        }

        // 当前简化实现：优先修复受影响的未排需求
        var orderedDemandKeys = affectedDemands
            .Concat(scheduleResult.UnscheduledDemandKeys.Except(affectedDemands))
            .ToList();

        // ── 2026-11-25（0号位 v1.5 §3.2 单例 162080 → H2 修复）：修复顺序改为**子先父后** ──
        //   原实现：`affectedDemands`（按种子命中）在前，其余未排需求按原顺序追加，
        //     **没有父子拓扑序**。若父件排在子件之前，父件修复时子件仍未排 ⇒ 再判一次
        //     `CHILD_UNAVAILABLE`；随后子件在同一循环里修好并回灌 `demandCompletion`，
        //     但父件**不会再次被尝试**（循环已过）⇒ 父件永久留在未排。
        //   ⇒ 本处按 `CrossMaterialParentToChildren` 做**稳定拓扑排序**（子先父后），
        //     其余相对顺序保持不变；**有环**时剩余节点按原顺序追加（不丢需求、不死循环）。
        orderedDemandKeys = OrderChildrenBeforeParents(orderedDemandKeys, constraints);

        // ── 2026-11-25（0号位 v1.5 §3.2 单例 162080）：**修复顺序是否父先于子**诊断 ──
        //   怀疑点：`orderedDemandKeys` 未做父子拓扑排序。若父件排在子件之前，父件修复时子件仍未排
        //   ⇒ 再判一次 CHILD_UNAVAILABLE；随后子件在同一循环修好并回灌 `demandCompletion`，
        //   但父件**不会再次被尝试**。本段**只统计并留痕**，不改变顺序、不改任何判定。
        if (constraints.CrossMaterialParentToChildren.Count > 0)
        {
            var order = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = 0; i < orderedDemandKeys.Count; i++) order[orderedDemandKeys[i]] = i;

            var inversions = 0;
            var samples = new List<string>(3);
            foreach (var kv in constraints.CrossMaterialParentToChildren)
            {
                if (!order.TryGetValue(kv.Key, out var parentPos)) continue;
                foreach (var child in kv.Value)
                {
                    if (!order.TryGetValue(child, out var childPos)) continue;
                    if (parentPos >= childPos) continue;   // 子先父后 = 正确
                    inversions++;
                    if (samples.Count < 3)
                    {
                        samples.Add($"父 {kv.Key}@{parentPos} 早于 子 {child}@{childPos}");
                    }
                }
            }

            constraints.TraceNotes.Add(new SolveTraceNote
            {
                Key = "(phase4-order)",
                ReasonCode = "PHASE4_REPAIR_ORDER_PARENT_BEFORE_CHILD",
                Level = inversions > 0 ? "Warning" : "Info",
                Message = $"Phase4 修复顺序共 {orderedDemandKeys.Count} 个需求；"
                          + $"**父件排在其子件之前**的边数 = {inversions}"
                          + (inversions > 0
                              ? $"（例：{string.Join("；", samples)}）⇒ 父件可能在子件修好前被判 CHILD_UNAVAILABLE，"
                                + "且不会再次被尝试；本诊断不改顺序，供定向定性。"
                              : "⇒ 本 Run 未见父先于子，非该原因。")
            });
        }

        // 块4（任务喂任务）：修复路径遵守子件完成下界。
        var demandCompletion = scheduleResult.ScheduledTasks
            .GroupBy(t => t.SourceDraftId)
            .ToDictionary(g => g.Key, g => g.Max(t => t.PlannedEndTime));

        // 2026-11-26（0号位 v1.8 §2.1）：父件重评用的**落定量**，从 Phase2 快照起步；
        //   本方法每修好一个单元就把该需求的净产出累加进去，**后来被评估的父件据此判「量够不够」**。
        var landedNet = new Dictionary<string, decimal>(
            scheduleResult.DemandLandedNet ?? new Dictionary<string, decimal>(), StringComparer.Ordinal);

        // 2026-11-26（0号位 v1.8 §2.1）：**从真实 Task 反推**已有落定量 —— Phase2 快照只覆盖
        //   「Phase2 内已登记」的需求；被 Phase4 修出来的子件（如 672862）不在快照里，
        //   不补这一趟，后评估的父件会把它当成「落定 0」而被误挡。
        //   口径：落定比例 = ΣTask.Quantity / 需求 PlannedProcessQty（满则取 NetOutputQty）。
        foreach (var d0 in request.LogicalProductionDemands)
        {
            if (string.IsNullOrEmpty(d0.LogicalDemandKey) || landedNet.ContainsKey(d0.LogicalDemandKey)) continue;
            if (d0.PlannedProcessQty <= 0m) continue;
            var q = 0m;
            // ⚠ 必须**连同上一段 `RepairWithPropagation` 已修出的 Task**一起算 ——
            //   子件（672862）的 3 个 Task 正是在那一段产出的，只数 `ScheduledTasks` 会漏掉它。
            foreach (var t in scheduleResult.ScheduledTasks.Concat(result.RepairedTasks))
            {
                if (string.Equals(t.SourceDraftId, d0.LogicalDemandKey, StringComparison.Ordinal)) q += t.Quantity;
            }
            if (q <= 0m) continue;
            var frac = q / d0.PlannedProcessQty;
            landedNet[d0.LogicalDemandKey] = frac >= 1m ? d0.NetOutputQty : d0.NetOutputQty * frac;
        }

        // P0-08：从已排 Task 反推各 PI 连续份额的完成时间，供修复路径的自由份额做下界。
        var continuityCompletionByPI = BuildContinuityCompletionByPI(request.LogicalProductionDemands, scheduleResult.ScheduledTasks);

        // ── 2026-10-25 运行中进度探针（2号位《单域可复现样本》§7.2）──
        //   Phase4 的修复单元**逐需求**展开（`ExpandRepairUnits`），单元总数事先不可知 ⇒
        //   这里按「待修复需求条数」口径报告进度（`Phase4UnitsTotal` = 本轮待修复需求数）。
        //   纯观测，不参与任何业务判定。
        SolverDiagnostics.SetPhase4UnitTotal(orderedDemandKeys.Count);
        int phase4Processed = 0;

        foreach (var demandKey in orderedDemandKeys)
        {
            SolverDiagnostics.SetPhase4UnitProgress(++phase4Processed);

            // 2026-10-26 取消支持（2号位《PV190 第二次现场》§6.3-4）：粒度＝一个修复单元。
            cancellationToken.ThrowIfCancellationRequested();

            var demand = request.LogicalProductionDemands
                .FirstOrDefault(d => d.LogicalDemandKey == demandKey);

            if (demand == null)
            {
                if (P4ChildTrace) TraceP4Drop(constraints, demandKey, "按逻辑键找不到需求");
                continue;
            }

            // ── P0-02（0号位 2026-10-08 §五 / §十一-1）：硬业务失败禁止普通修复 ──
            if (scheduleResult.IsBatchPolicyHardFailure(demandKey))
            {
                if (P4ChildTrace) TraceP4Drop(constraints, demandKey, "批策略硬失败");
                result.StillUnscheduledKeys.Add(demandKey);
                continue;
            }

            // ── 0号位 v1.7 Q4 / N-06（2026-11-19）：**PI/Stage 合法上限 = 0 ⇒ 整条未排** ──
            //   正常业务未排，但 Phase4 **绝不能**拿原需求净量去「修复」（会直接突破法定上限）。
            if (scheduleResult.IsPiLegalQuantityBlocked(demandKey))
            {
                if (P4ChildTrace) TraceP4Drop(constraints, demandKey, "PI合法量阻断");
                result.StillUnscheduledKeys.Add(demandKey);
                continue;
            }

            // 块4：父件缺料（子件未排成）→ 保持 Unscheduled，不得被修复绕过。
            var missingKids = new List<string>();
            var dynamicMaterialFloor = GetDynamicMaterialFloor(
                demandKey, constraints, demandCompletion, out bool childUnavailable, missingKids);
            if (childUnavailable)
            {
                // 2026-11-26（0号位 v1.7 §3「父是否入重评队列/为何未入」）：只在开门时留痕。
                //   `APS_P4_CHILD_TRACE=1`（默认关，零开销）⇒ 记录父件在 Phase4 队列里的位置、
                //   每个缺失子件是否已在 `demandCompletion`、以及子件在未排队列里的位置。
                if (P4ChildTrace)
                {
                    var queue = scheduleResult.UnscheduledDemandKeys;
                    var kids = string.Join("，", missingKids.Select(k =>
                        $"{k}(完成表={(demandCompletion.ContainsKey(k) ? "有" : "无")},"
                        + $"队列位={(queue.IndexOf(k) >= 0 ? queue.IndexOf(k).ToString() : "不在")})"));
                    constraints.TraceNotes.Add(new SolveTraceNote
                    {
                        Key = demandKey,
                        ReasonCode = "PHASE4_CHILD_UNAVAILABLE_SKIP",
                        Level = "Info",
                        Message = $"Phase4 跳过父件：父队列位={queue.IndexOf(demandKey)}；子件 {kids}"
                                  + "（顺序：子件若排在父件之后 ⇒ 本轮修复到的子件不可能被父件看到）"
                    });
                }
                result.StillUnscheduledKeys.Add(demandKey);
                continue;
            }

            // ── K06-3（0号位 v2.16 §3；v2.21 §3.1-3）：共享供给逐父顺序台账改为**逐单元**求下界 ──
            //   需求级不再用「全边剩余量」一次性卡死：父剩 40、可用 20、批策略允许 20 批时，
            //   应由单元按实际批净量判断；只有该单元实际需要的量不足才局部未闭合。
            //   （逐单元调用见下方 `foreach (repairUnits)`。）

            // P0-08：同 PI 自由份额不得排到连续份额之前（也不得与其时间重叠）。
            if (!demand.IsContinuation && !string.IsNullOrEmpty(demand.ProductionInstructionNo)
                && continuityCompletionByPI.TryGetValue(demand.ProductionInstructionNo!, out var contEnd)
                && contEnd > dynamicMaterialFloor)
            {
                dynamicMaterialFloor = contEnd;
            }

            // 调试 trace（未设 APS_PHASE5_FLOOR_TRACE 时零开销）
            PhaseTwoInitialScheduler.TraceCrossMaterialFloor(
                "P4_FLOOR", demandKey, dynamicMaterialFloor,
                $"childUnavailable={childUnavailable};path=propagation");

            // P0-03：**逐批**修复 —— 局部修复的基本单位 = **执行批**（0号位 (7).md §六），
            //   每批带本批键 + 本批数量；不得用整份需求数量重建，不得把 Batch-002 写回 Batch-001 的键。
            //   P0-03 整改：单元 = **未落定执行批**（已成功批不展开）。
            var repairUnits = ExpandRepairUnits(demand, scheduleResult, constraints, demandBatchIndex);
            var repairedBatchCount = 0;

            // R11：`MaxRepairAttempts` 诊断阈值（超阈值只留痕，不砍尝试 —— 理由见方法注释）。
            ReportRepairAttemptsThreshold(request, constraints, demandKey, repairUnits.Count, "propagation");

            // 缺料原因码**需求级**去重：`ExpandRepairUnits` 会按执行批展开成多个单元，
            //   同一需求每个单元都缺料 ⇒ 不去重会在 TraceNotes 里堆出等价重复行。
            var materialShortReported = new HashSet<string>(StringComparer.Ordinal);

            foreach (var (unitBatchKey, unitDemand) in repairUnits)
            {
                long swP4Try = SolverDiagnostics.HotspotStart();

                // ── v2.21 §3.1-3：按**本单元实际批净量**求共享供给下界 ──
                //   不足 ⇒ 本单元不修（不是整需求一刀切）；其后单元仍可各自试。
                var unitFloor = dynamicMaterialFloor;
                var unitReservations = new Dictionary<string, decimal>(StringComparer.Ordinal);
                var unitFloorStatus = TryApplyRequiredQuantityFloor(
                    request, scheduleResult, result.RepairedTasks, demandKey, constraints,
                    unitReservations, k06FloorFallbackReported, ref unitFloor,
                    out var unitReservationDetails,
                    attemptQty: unitDemand.NetOutputQty);
                if (unitFloorStatus == PhaseTwoInitialScheduler.SharedSupplyFloorStatus.SupplyUnreached)
                {
                    continue;
                }

                // ── 2026-12-04（0号位 v2.14 §2 Q2/Q3）：**候选事务** ──
                //   单元写集（占用/时间线/后继 Setup）全部记入事务；失败整体撤销，成功前先硬校验。
                var unitTx = new K06RepairUnitTransaction();
                var repairedTasks = TryResourceSwitch(
                    unitDemand,
                    unitBatchKey,
                    constraints,
                    resourceOccupancy,
                    successorLookup,   // R08 §二.3：插入后邻接重算要按资源二分找「后继 Task」（索引懒建，见 SuccessorLookup）
                    request,
                    unitFloor,
                    out var materialInsufficient,
                    unitTx.Journal,
                    unitTx: unitTx,
                    k07Tasks: scheduleResult.ScheduledTasks.Concat(result.RepairedTasks).ToList());
                SolverDiagnostics.HotspotEnd(swP4Try, SolverDiagnostics.Hotspot.Phase4TrySwitch);

                if (repairedTasks.Count == 0)
                {
                    // 传了 journal ⇒ 撤回由调用方负责（`TryResourceSwitchOnGraph` 不再自撤）。
                    unitTx.Rollback(resourceOccupancy, constraints.ProductTimeline, scheduleResult.ScheduledTasks);

                    // **不静默**（0号位 2026-10-26 P0 ③）：缺料 ⇒ 单独原因码，
                    //   与「无可用时间槽 / 无合格资源」分开，否则下游无法定位到底该找采购还是找工艺。
                    if (materialInsufficient && materialShortReported.Add(demandKey))
                    {
                        ReportPhase4MaterialInsufficient(constraints, demand, unitDemand);
                    }
                    continue;
                }

                // ── 提交前硬校验（v2.14 实施门禁 (2)(3)）──
                //   任一不过 ⇒ **一处不改**（撤销本单元写集），需求回落未排，不伪造成功。
                var existingBeforeCommit = new List<FinalTaskDraft>(
                    scheduleResult.ScheduledTasks.Count + result.RepairedTasks.Count);
                existingBeforeCommit.AddRange(scheduleResult.ScheduledTasks);
                existingBeforeCommit.AddRange(result.RepairedTasks);
                if (!K06RepairUnitTransaction.ValidateBeforeCommit(
                        repairedTasks,
                        existingBeforeCommit,
                        immovableTasks,
                        resourceOccupancy,
                        unitTx.Journal.AddedWindows,
                        out var unitRefusal))
                {
                    unitTx.Rollback(resourceOccupancy, constraints.ProductTimeline, scheduleResult.ScheduledTasks);
                    constraints.TraceNotes.Add(new SolveTraceNote
                    {
                        Key = demandKey,
                        ReasonCode = "K06_UNIT_REJECTED",
                        Level = "Warning",
                        Message = $"批 `{unitBatchKey}` 提交前校验未通过，本单元整体撤销：{unitRefusal}"
                    });
                    continue;
                }

                // 0号位 v2.19 §3/§4：**锁定后继不得被 Setup 改写**（整体拒绝，不跳过）。
                if (!K06RepairUnitTransaction.ValidateSuccessorRewrites(
                        unitTx, immovableTasks, existingBeforeCommit, resourceOccupancy, out var successorRefusal))
                {
                    unitTx.Rollback(resourceOccupancy, constraints.ProductTimeline, scheduleResult.ScheduledTasks);
                    constraints.TraceNotes.Add(new SolveTraceNote
                    {
                        Key = demandKey,
                        ReasonCode = "K06_UNIT_REJECTED",
                        Level = "Warning",
                        Message = $"批 `{unitBatchKey}` 提交前校验未通过，本单元整体撤销：{successorRefusal}"
                    });
                    continue;
                }

                // v2.29 §2.3：**先核完整写集再提交** —— 任一子件明细缺失/合计不符 ⇒ 整单元撤销。
                //   改前：边写边跳过，最后 Task 已 AddRange、账只提交了一部分 ⇒ 半本账 + 幽灵 Task。
                if (!CommitSharedSupplyReservations(
                        request, scheduleResult, result.RepairedTasks, constraints, demandKey, unitReservations,
                        unitReservationDetails, out var reservationRefusal))
                {
                    unitTx.Rollback(resourceOccupancy, constraints.ProductTimeline, scheduleResult.ScheduledTasks);
                    constraints.TraceNotes.Add(new SolveTraceNote
                    {
                        Key = demandKey,
                        ReasonCode = "K06_UNIT_REJECTED",
                        Level = "Warning",
                        Message = $"批 `{unitBatchKey}` 共享供给预留明细不完整，本单元整体撤销：{reservationRefusal}"
                    });
                    continue;
                }

                repairedBatchCount++;
                result.RepairedTasks.AddRange(repairedTasks);

                landedNet[demandKey] = landedNet.TryGetValue(demandKey, out var acc0) ? acc0 + unitDemand.NetOutputQty : unitDemand.NetOutputQty;

                // ── 2026-10-28（跨物料越序真因）：修复出的 Task 必须回灌 `demandCompletion` ──
                //   原实现 `demandCompletion` 只在本方法开头由 `scheduleResult.ScheduledTasks` **建一次**、
                //   整段循环不刷新 ⇒ 本需求修复出的 Task（更晚的 End）对**后继父件**不可见，
                //   父件在 `GetDynamicMaterialFloor` 里读到的是「子件修复之前」的旧完成时间
                //   ⇒ 正排按过早下界开工 ⇒ 跨物料越序（Phase5 校验一票打成 FinalTask=0）。
                //   与紧随其后的 `continuityCompletionByPI` 同纪律：**只取 max、单调不减**，
                //   不存在把任何时间提前的可能，故不降低任何已排目标。
                //   ⚠ 定性口径（0号位 2026-10-28《R07R08_致1号位更正回复_v1.1_20261028.md》第 5 条）：
                //     本段是「**机理可疑、待 Run 证因果**」的整改 —— 它消除的是一条**可达的**陈旧读路径
                //     （隔离用例 `CrossMaterialPhase4RepairFloorTests` 可证：去掉本段即父件提前）；
                //     但 PV190 run 的现场失败**已查明不是它**（真因是合批延长，见
                //     `CrossMaterialMergeFloorTests`）。故**不得**据此宣称已修好任何实跑缺陷。
                //   键域：`SourceDraftId == LogicalDemandKey`（`PhaseTwoInitialScheduler.cs:4851`/`:6375`），
                //   与 `GetDynamicMaterialFloor` 的查表键同域（`PhaseTwoInitialScheduler.cs:1538`）。
                foreach (var repairedGroup in repairedTasks.GroupBy(t => t.SourceDraftId))
                {
                    if (string.IsNullOrEmpty(repairedGroup.Key)) continue;
                    var repairedEnd = repairedGroup.Max(t => t.PlannedEndTime);
                    if (!demandCompletion.TryGetValue(repairedGroup.Key, out var existingCompletion)
                        || repairedEnd > existingCompletion)
                    {
                        demandCompletion[repairedGroup.Key] = repairedEnd;
                    }
                }

                // ── NEW-P1-01（0号位 2026-10-09《APS_V1_4_20261009.md》§三）：**Phase4 修复批亦须留批级方向痕** ──
                //   复审判词（成立）：Phase2 只在**有胜出候选**时登记 `ResolvedBatchDirections`；未落定批
                //   （所有 Routing 试排均不成功）无方向留痕，Phase4 修复出的 Task 虽带批键却查不到批级方向
                //   ⇒ Phase5 回落需求级/Run 级 ⇒ 可能误动或误锁该批。
                //   **不变量（代码可证）**：Phase4 的**全部**放置路径都是**正排** —— 两处逐批修复循环
                //   （`RepairWithPropagation` / `RepairUnscheduledDemands`）均经 `TryResourceSwitch` 以
                //   `earliestStart` 为下界、只调 `FindForwardSlot`（本文件放置调用 `:319`/`:1105`/`:1569` 全为
                //   `FindForwardSlot`，**无任何倒排/交期锚定路径**）⇒ 修复批的**实际落定方向唯一且恒为
                //   `FORWARD`**。故此处登记**本批实际方向**（可追溯到本批键），而非回落猜测。
                //   已落定批不在修复单元内（`ExpandRepairUnits` 只取 `FailedExecutionBatches`）⇒ `TryAdd`
                //   保证不覆盖 Phase2 的既有登记（零回归）。
                //   ⚠ 不得改变冻结的 Route/Path/批身份：取图走 `TryGetBatchRoutingGraph(unitBatchKey, ...)`
                //      （批键 → 本批路径 → 需求固定路径 → 唯一那条），本处只登记方向、不动任何身份字段。
                constraints.ResolvedBatchDirections.TryAdd(unitBatchKey, SchedulingDirectionResolver.Forward);

                // P0-08：修复出连续份额时登记完成时间，供后续同 PI 自由份额做下界。
                if (unitDemand.IsContinuation && !string.IsNullOrEmpty(unitDemand.ProductionInstructionNo))
                {
                    var repairEnd = repairedTasks.Max(t => t.PlannedEndTime);
                    if (!continuityCompletionByPI.TryGetValue(unitDemand.ProductionInstructionNo!, out var existingEnd) || repairEnd > existingEnd)
                        continuityCompletionByPI[unitDemand.ProductionInstructionNo!] = repairEnd;
                }

                // 更新资源占用
                foreach (var task in repairedTasks)
                {
                    // 非资源 Task（ResourceId=NULL）不占资源，跳过登记
                    if (task.ResourceId is not int ridRep) continue;
                    if (!resourceOccupancy.ContainsKey(ridRep))
                    {
                        resourceOccupancy[ridRep] = new List<TimeWindow>();
                    }
                    // P0-02 口径：Task 占用从 Setup 起点算起（与 BuildResourceOccupancy 及移除口径一致）。
                    // 旧写法用 PlannedStartTime（加工起点）会漏登 Setup 那一段，导致后续 Task 被排进本 Task 的 Setup 窗口。
                    var occStart = task.PlannedStartTime.AddMinutes(-(double)task.SetupTime);
                    AddOccupancyWindowSorted(resourceOccupancy, ridRep, new TimeWindow(occStart, task.PlannedEndTime));
                }

                PhaseFourOverlapDiag.Check("P4_PROP_UNIT", resourceOccupancy, repairedTasks,
                    $"demand={demandKey} unit={unitBatchKey}");
            }

            // ── P0-03（0号位 2026-10-08 §六 / §十一-2）：需求级成功条件 = **所有未落定批全部修复成功** ──
            //   旧形态 `repairedAnyBatch`（任一批修出即算需求已修）会同时造成三个错误结果：
            //     ① 已成功批被重复生产；② 失败批没排出来；③ Demand 却不再标记 Unscheduled。
            if (repairedBatchCount < repairUnits.Count)
            {
                result.StillUnscheduledKeys.Add(demandKey);
            }

            // 台账预留已在每个成功单元内 `CommitSharedSupplyReservations` 逐条提交（v2.21 §3.1-3）；
            // 失败单元不提交，需求级不再按全边剩余量二次记账。
        }

        return result;
    }

    /// <summary>
    /// Base/FULL模式：传统修复未排程需求
    /// </summary>
    /// <summary>
    /// 2026-10-20 二十四处：按 `LogicalDemandKey` 取需求（索引优先、原线性查找兜底）。
    ///   `key` 为 null 或索引未命中 ⇒ 回落原 `FirstOrDefault`，与改前**逐字等价**。
    /// </summary>
    private static LogicalProductionDemand? FindDemandByLogicalKey(
        DomainSolveRequest request,
        Dictionary<string, LogicalProductionDemand> index,
        string? key)
        => key is not null && index.TryGetValue(key, out var indexed)
            ? indexed
            : request.LogicalProductionDemands.FirstOrDefault(d => d.LogicalDemandKey == key);

    private static void TraceP4Drop(ConstraintContext constraints, string demandKey, string why)
        => constraints.TraceNotes.Add(new SolveTraceNote
        {
            Key = demandKey,
            ReasonCode = "PHASE4_DROP_TRACE",
            Level = "Info",
            Message = $"Phase4 未进入修复：{why}"
        });

    /// <summary>2026-11-26：P0-3 时序诊断开关（默认关，零开销）。</summary>
    private static readonly bool P4ChildTrace =
        Environment.GetEnvironmentVariable("APS_P4_CHILD_TRACE") == "1";

    private RepairResult RepairUnscheduledDemands(
        DomainSolveRequest request,
        InitialScheduleResult scheduleResult,
        ConstraintContext constraints,
        Dictionary<int, List<TimeWindow>> resourceOccupancy)
    {
        var result = new RepairResult();

        // R08 §二.3：插入后邻接校验用的「后继 Task」索引（懒建；本路径不替换已排 Task ⇒ 不会失效）。
        var successorLookup = new SuccessorLookup(scheduleResult.ScheduledTasks);
        // 0号位 v1.47 §4.1：按需求×批的 Task 索引，跨需求复用（原每需求一次全域扫描）。
        var demandBatchIndex = new DemandBatchIndex(scheduleResult.ScheduledTasks);
        // 2026-12-04（v2.14 门禁 (2)）：提交前校验用的不可移动集合（与传播路径同源）。
        var immovableTasks = IdentifyImmovableTasks(request, scheduleResult.ScheduledTasks);
        // 2026-12-04（K06-3）：真实份额索引 + 回落留痕去重（与传播路径同口径）。
        var k06SharesByTask = BuildK06ShareIndex(scheduleResult, request);
        var k06FloorFallbackReported = new HashSet<string>(StringComparer.Ordinal);

        // 2026-10-20 二十四次定位：Phase4 5.5 s（ΣPhase 的 18.7%）此前**零埋点**，先切三块。纯观测。
        long swP4Prep = SolverDiagnostics.HotspotStart();

        // 块4（任务喂任务）：从已排 Task 反推每个 demand 的完成时间，修复路径据此遵守子件完成下界。
        var demandCompletion = scheduleResult.ScheduledTasks
            .GroupBy(t => t.SourceDraftId)
            .ToDictionary(g => g.Key, g => g.Max(t => t.PlannedEndTime));

        // 2026-11-26（0号位 v1.8 §2.1）：父件重评用的落定量（同 RepairWithPropagation 口径）。
        var landedNet = new Dictionary<string, decimal>(
            scheduleResult.DemandLandedNet ?? new Dictionary<string, decimal>(), StringComparer.Ordinal);

        // P0-08：从已排 Task 反推各 PI 连续份额的完成时间，供修复路径的自由份额做下界。
        var continuityCompletionByPI = BuildContinuityCompletionByPI(request.LogicalProductionDemands, scheduleResult.ScheduledTasks);

        SolverDiagnostics.HotspotEnd(swP4Prep, SolverDiagnostics.Hotspot.Phase4Prep);

        // ── 2026-10-20 二十四处：未排需求按 `LogicalDemandKey` 建一次索引 ──
        //   旧写法在「未排需求数 × 全部需求数」上做线性 `FirstOrDefault`（16k 档 2,561 × 5,333 ≈ 1,365 万次比较）。
        //   等价性：索引按 `LogicalProductionDemands` 的**列表次序**插入并 `TryAdd`（先到者胜）
        //   ⇒ 命中项与 `FirstOrDefault` 的「第一个相等者」**逐字相同**；未命中回落原 `FirstOrDefault`
        //   （覆盖 `demandKey` 为 null 等索引无法承载的情形），语义零变化。
        var demandByLogicalKey = new Dictionary<string, LogicalProductionDemand>(StringComparer.Ordinal);
        foreach (var d0 in request.LogicalProductionDemands)
        {
            if (d0.LogicalDemandKey is string k0) demandByLogicalKey.TryAdd(k0, d0);
        }

        // ── 2026-10-28 运行中进度探针（补 FULL 路径缺口）──
        //   原实现只在 Candidate/传播路径（`RepairWithPropagation:658`/`:663`）接了
        //   `SetPhase4UnitTotal` / `SetPhase4UnitProgress`，而 PV190 这类 FULL Run 走的是**本方法**
        //   ⇒ CSV 的 `p4_done/p4_total` 全程 0/0，跑批中途只能看耗时、给不出百分比
        //   （2026-10-28 实测：Phase4 已跑 361 秒仍是 0/0，只能靠 CPU 占用反推它在干活）。
        //   口径与传播路径一致：**按待修复需求条数**（`ExpandRepairUnits` 的单元数事先不可知）。
        //   纯观测，不参与任何业务判定。
        SolverDiagnostics.SetPhase4UnitTotal(scheduleResult.UnscheduledDemandKeys.Count);
        int phase4Processed = 0;

        foreach (var demandKey in scheduleResult.UnscheduledDemandKeys)
        {
            SolverDiagnostics.SetPhase4UnitProgress(++phase4Processed);

            var demand = FindDemandByLogicalKey(request, demandByLogicalKey, demandKey);

            if (demand == null) continue;

            // ── P0-02（0号位 2026-10-08《未命名的Markdown文件 (1)(1).md》§五 / §十一-1）──
            //   硬业务失败（`BATCH_POLICY_MISSING` / `BATCH_POLICY_CONFLICT`）⇒ **NonRepairable**：
            //   **禁止**进入普通 Local Repair。否则 Phase4 会把「Qty10/Min6/Max6」当成普通「资源/日历没排下」
            //   重新 Resource Switch / Split / Local Repair，最终产出绕过 Min/Max 硬约束的非法 FinalTask。
            if (scheduleResult.IsBatchPolicyHardFailure(demandKey))
            {
                result.StillUnscheduledKeys.Add(demandKey);
                continue;
            }

            // 0号位 v1.7 Q4 / N-06：PI/Stage 合法上限 = 0 ⇒ 同样禁止绕过上限去修复。
            if (scheduleResult.IsPiLegalQuantityBlocked(demandKey))
            {
                result.StillUnscheduledKeys.Add(demandKey);
                continue;
            }

            // MSDC Stage 级隔离（0号位 裁决 v1.2 §4 MSDC，2026-12-16）：必要链穿过缺/冲突 MSDC Stage 的需求
            //   = 真实硬阻断，**NonRepairable**。缺行 Stage 的工序已按 Stage 级剔除 ⇒ 图残缺，若放行 Phase4
            //   资源切换会用残图把剩余工序救回**部分链当完整成功**（裁决「不能删缺行工序后当完整成功」禁止）。
            //   与 BATCH_POLICY/PI 硬失败同口径：保持 Unscheduled，不得被修复绕过。同物料独立完整链需求不在此集合。
            if (constraints.MissingDepartmentContextDemandKeys.Contains(demandKey))
            {
                result.StillUnscheduledKeys.Add(demandKey);
                continue;
            }

            // 块4：父件缺料（子件未排成）→ 保持 Unscheduled，不得被修复绕过。
            var dynamicMaterialFloor = GetDynamicMaterialFloor(
                demandKey, constraints, demandCompletion, out bool childUnavailable,
                demandLandedNet: landedNet,
                parentNetOutputQty: demand.NetOutputQty);
            if (childUnavailable)
            {
                result.StillUnscheduledKeys.Add(demandKey);
                continue;
            }

            // ── K06-3（v2.16 §3；v2.21 §3.1-3）：共享供给下界改为**逐单元**求 ──
            //   需求级不再用全边剩余量卡死；每个修复单元按实际批净量判断（见下方单元循环）。
            // P0-08：同 PI 自由份额不得排到连续份额之前（也不得与其时间重叠）。
            if (!demand.IsContinuation && !string.IsNullOrEmpty(demand.ProductionInstructionNo)
                && continuityCompletionByPI.TryGetValue(demand.ProductionInstructionNo!, out var contEnd)
                && contEnd > dynamicMaterialFloor)
            {
                dynamicMaterialFloor = contEnd;
            }

            // 调试 trace（未设 APS_PHASE5_FLOOR_TRACE 时零开销）
            PhaseTwoInitialScheduler.TraceCrossMaterialFloor(
                "P4_FLOOR", demandKey, dynamicMaterialFloor,
                $"childUnavailable={childUnavailable};path=unscheduled");

            // P0-03：**逐批**修复（同上方 Base 路径；基本单位 = 执行批）。
            //   P0-03 整改：单元 = **未落定执行批**（已成功批不展开）。
            var repairUnits = ExpandRepairUnits(demand, scheduleResult, constraints, demandBatchIndex);
            var repairedBatchCount = 0;

            // R11：`MaxRepairAttempts` 诊断阈值（超阈值只留痕，不砍尝试 —— 理由见方法注释）。
            ReportRepairAttemptsThreshold(request, constraints, demandKey, repairUnits.Count, "unscheduled");
            // 缺料原因码**需求级**去重：`ExpandRepairUnits` 会按执行批展开成多个单元，
            //   同一需求每个单元都缺料 ⇒ 不去重会在 TraceNotes 里堆出等价重复行。
            var materialShortReported = new HashSet<string>(StringComparer.Ordinal);
            // 2026-11-20：Phase2 报过 `P2_NO_SLOT`（单窗装不下）的需求，若「常规修复 + 跨窗兜底」后仍 0 Task，
            //   必须留一条**可定位**的 Phase4 明细 —— 否则最终只看得到 Phase2 的「单窗装不下」，
            //   无法判断是 Phase4 没兜住、还是连跨窗也凑不够（本号位 实测：存在**单独跑也排不下**的样本）。
            var noSlotAfterRepairReported = new HashSet<string>(StringComparer.Ordinal);
            // 2026-11-20：跨窗探针明细单独去重（**不能**与上方 `noSlotAfterRepairReported` 共用 ——
            //   共用会让探针那一行把键吃掉，下面真正的 `PHASE4_NO_TASK_AFTER_REPAIR` 再也不发）。
            var crossWindowProbeReported = new HashSet<string>(StringComparer.Ordinal);

            foreach (var (unitBatchKey, unitDemand) in repairUnits)
            {
                long swP4Try = SolverDiagnostics.HotspotStart();
                var unitDemandKey = demandKey ?? string.Empty;

                // ── v2.21 §3.1-3：按**本单元实际批净量**求共享供给下界；不足只跳过本单元 ──
                var unitFloor = dynamicMaterialFloor;
                var unitReservations = new Dictionary<string, decimal>(StringComparer.Ordinal);
                var unitFloorStatus = TryApplyRequiredQuantityFloor(
                    request, scheduleResult, result.RepairedTasks, unitDemandKey, constraints,
                    unitReservations, k06FloorFallbackReported, ref unitFloor,
                    out var unitReservationDetails,
                    attemptQty: unitDemand.NetOutputQty);
                if (unitFloorStatus == PhaseTwoInitialScheduler.SharedSupplyFloorStatus.SupplyUnreached)
                {
                    continue;
                }

                // 2026-11-27（0号位 v1.7 §C）：第一次尝试的写入由调用方持有日志 ⇒ 失败时**完整回滚**，
                //   并把它的落点当作「已否决位置」传给重试（候选变更，见 avoidPlacements）。
                // 2026-12-04（v2.14 §2 Q2/Q3）：日志升级为**单元事务**（含后继 Setup 写集与提交前校验）。
                var unitTx = new K06RepairUnitTransaction();
                var repairedTasks = TryResourceSwitch(
                    unitDemand,
                    unitBatchKey,
                    constraints,
                    resourceOccupancy,
                    successorLookup,   // R08 §二.3：插入后邻接重算要按资源二分找「后继 Task」（索引懒建，见 SuccessorLookup）
                    request,
                    unitFloor,
                    out var materialInsufficient,
                    unitTx.Journal,
                    unitTx: unitTx,
                    k07Tasks: scheduleResult.ScheduledTasks.Concat(result.RepairedTasks).ToList());
                SolverDiagnostics.HotspotEnd(swP4Try, SolverDiagnostics.Hotspot.Phase4TrySwitch);

                // ── PV195 跨窗最后兜底（2026-10-29）──
                //   常规修复（Resource Switch / Routing 裁剪 / 有限 Split）对本批**一个 Task 都没排出**
                //   ⇒ 本批今天的结果就是 0 个 Task。**只有这种时候**才允许跨日历窗重试**一次**：
                //   临时把 `AllowCrossWindowSlot` 置 true，`FindForwardSlot` 末尾才会走 `CrossWindowSlotLocator`
                //   （那里还有第二层闸门：时长必须长于该资源**最长**日历窗）。出块即还原，不残留给后面的批。
                //   ⚠ 不做这一步的后果就是 PV195：2,898.56 分钟的工序 vs 最长日历窗 540 分钟，
                //     单窗恒装不下 ⇒ 该需求每一轮都是 0 Task。
                //   ⚠ 为什么不在常态找槽里开：14:18 全量 Unit 实测，无条件开跨窗会让 6 个既有用例变形
                //     （`P0_01` 的「Phase2 排不下 → Phase4 拆 2×45」被跨窗整段排下成 1 个 Task；合批、批数、批血缘同源）。
                //   ⚠ 只做**一次**重试，不递归：重试仍为 0 ⇒ 照旧进 `StillUnscheduledKeys`，原因码不变。
                // 2026-11-20（本号位）：跨窗兜底**加探针**（纯观测）。同一次重试里逐资源记录
                //   `CrossWindowSlotLocator` 的出口（命中／日历走到头／时长未超最长窗／无日历）
                //   ⇒ 重试仍 0 Task 时能用一条 `PHASE4_XW_PROBE` 说明「到底哪条分支挡住的」，
                //   而不是只看得到 Phase2 的「单窗装不下」。探针不改任何返回值。
                var crossWindowProbe = repairedTasks.Count == 0 ? CrossWindowSlotLocator.BeginProbe() : null;
                try
                {
                    if (repairedTasks.Count == 0)
                    {
                        // ── 2026-11-27（0号位 v1.7 §C）：失败事务的原子性 + 候选变更 ──
                        //   ① 原子性：第一次尝试写进去的占用/时间线**先撤干净**再重试，
                        //      否则重试会看见自己留下的幽灵块（r14493 修的就是这条，但只撤了一层）；
                        //   ② 候选变更：把第一次尝试的落点列为「已否决」，重试**不再落回同一劣质位置**；
                        //   ③ 已落定的合法批不受影响：只有在本次 0 Task 时才走这里。
                        unitTx.Rollback(resourceOccupancy, constraints.ProductTimeline, scheduleResult.ScheduledTasks);
                        var avoidPlacements = unitTx.Journal.AddedStarts;

                        var previousAllowCrossWindow = constraints.AllowCrossWindowSlot;
                        constraints.AllowCrossWindowSlot = true;
                        try
                        {
                            repairedTasks = TryResourceSwitch(
                                unitDemand,
                                unitBatchKey,
                                constraints,
                                resourceOccupancy,
                                successorLookup,
                                request,
                                dynamicMaterialFloor,
                                out materialInsufficient,
                                unitTx.Journal,
                                avoidPlacements,
                                unitTx);
                        }
                        finally
                        {
                            constraints.AllowCrossWindowSlot = previousAllowCrossWindow;
                        }
                    }
                }
                finally
                {
                    crossWindowProbe?.Dispose();
                }

                // 2026-11-26｜定向链式探针：把**每一次**跨窗定位（不只「最接近成功」那一次）落成 TSV。
                //   报文 `Summary()` 只给一条最接近的；查根因时要看**每个资源**的出口与累计，
                //   ⇒ 这里按白名单需求全量落。未配环境变量 ⇒ 恒 false，零开销。
                if (crossWindowProbe is not null && ChainTrace.IsTarget(demandKey))
                {
                    foreach (var rec in crossWindowProbe.Records)
                    {
                        ChainTrace.Write(demandKey, unitBatchKey, "P4", "-", "-", "XW_REC",
                            resource: rec.ResourceId.ToString(),
                            a: ChainTrace.T(rec.EarliestStart),
                            b: $"{ChainTrace.M(rec.NeedMinutes)}/{ChainTrace.M(rec.AccumulatedMinutes)}",
                            note: $"outcome={rec.Outcome};shortfall={ChainTrace.M(rec.NeedMinutes - rec.AccumulatedMinutes)}"
                                  + $";resets={rec.Resets};usableWin={rec.UsableWindows};skippedWin={rec.SkippedWindows}"
                                  + $";longest={ChainTrace.M(rec.LongestWindowMinutes)}"
                                  + $";calEnd={(rec.LastCalendarEnd.HasValue ? ChainTrace.T(rec.LastCalendarEnd.Value) : "-")}");
                    }
                }

                if (repairedTasks.Count == 0 && crossWindowProbe is not null
                    && crossWindowProbeReported.Add(demandKey ?? string.Empty)
                    && scheduleResult.Phase2BlockedDetails.TryGetValue(demandKey ?? string.Empty, out var probePhase2Detail)
                    && probePhase2Detail.Contains("P2_NO_SLOT", StringComparison.Ordinal))
                {
                    constraints.TraceNotes.Add(new SolveTraceNote
                    {
                        Key = demandKey ?? string.Empty,
                        ReasonCode = "PHASE4_XW_PROBE",
                        Message = $"跨窗兜底后仍 0 Task（批={unitBatchKey}）。{crossWindowProbe.Summary()}",
                        Level = "Info"
                    });
                }

                if (repairedTasks.Count == 0)
                {
                    // 传了 journal ⇒ 撤回由调用方负责（两次尝试的残留一并撤净）。
                    unitTx.Rollback(resourceOccupancy, constraints.ProductTimeline, scheduleResult.ScheduledTasks);

                    // **不静默**（0号位 2026-10-26 P0 ③）：缺料 ⇒ 单独原因码，
                    //   与「无可用时间槽 / 无合格资源」分开，否则下游无法定位到底该找采购还是找工艺。
                    if (materialInsufficient && materialShortReported.Add(demandKey))
                    {
                        ReportPhase4MaterialInsufficient(constraints, demand, unitDemand);
                    }

                    // 2026-11-20：Phase2 单窗装不下的需求，Phase4「常规修复 + 跨窗兜底」后仍为 0 Task ⇒
                    //   留一条可定位明细（真实成因要看这条，而不是 Phase2 的旧文案）。
                    if (!materialInsufficient
                        && noSlotAfterRepairReported.Add(demandKey ?? string.Empty)
                        && scheduleResult.Phase2BlockedDetails.TryGetValue(demandKey ?? string.Empty, out var phase2Detail)
                        && phase2Detail.Contains("P2_NO_SLOT", StringComparison.Ordinal))
                    {
                        constraints.TraceNotes.Add(new SolveTraceNote
                        {
                            Key = demandKey ?? string.Empty,
                            ReasonCode = "PHASE4_NO_TASK_AFTER_REPAIR",
                            Message = $"Phase4 常规修复与跨日历窗兜底后仍 0 Task（批={unitBatchKey}）。"
                                    + $"Phase2 原始明细：{phase2Detail}",
                            Level = "Warning"
                        });
                    }
                    continue;
                }

                // ── 提交前硬校验（v2.14 实施门禁 (2)(3)）：不过 ⇒ 本单元整体撤销 ──
                var existingBeforeCommit = new List<FinalTaskDraft>(
                    scheduleResult.ScheduledTasks.Count + result.RepairedTasks.Count);
                existingBeforeCommit.AddRange(scheduleResult.ScheduledTasks);
                existingBeforeCommit.AddRange(result.RepairedTasks);
                if (!K06RepairUnitTransaction.ValidateBeforeCommit(
                        repairedTasks,
                        existingBeforeCommit,
                        immovableTasks,
                        resourceOccupancy,
                        unitTx.Journal.AddedWindows,
                        out var unitRefusal))
                {
                    unitTx.Rollback(resourceOccupancy, constraints.ProductTimeline, scheduleResult.ScheduledTasks);
                    constraints.TraceNotes.Add(new SolveTraceNote
                    {
                        Key = demandKey ?? string.Empty,
                        ReasonCode = "K06_UNIT_REJECTED",
                        Level = "Warning",
                        Message = $"批 `{unitBatchKey}` 提交前校验未通过，本单元整体撤销：{unitRefusal}"
                    });
                    continue;
                }

                // 0号位 v2.19 §3/§4：**锁定后继不得被 Setup 改写**（整体拒绝，不跳过）。
                if (!K06RepairUnitTransaction.ValidateSuccessorRewrites(
                        unitTx, immovableTasks, existingBeforeCommit, resourceOccupancy, out var successorRefusal))
                {
                    unitTx.Rollback(resourceOccupancy, constraints.ProductTimeline, scheduleResult.ScheduledTasks);
                    constraints.TraceNotes.Add(new SolveTraceNote
                    {
                        Key = demandKey ?? string.Empty,
                        ReasonCode = "K06_UNIT_REJECTED",
                        Level = "Warning",
                        Message = $"批 `{unitBatchKey}` 提交前校验未通过，本单元整体撤销：{successorRefusal}"
                    });
                    continue;
                }

                // v2.29 §2.3：**先核完整写集再提交** —— 任一子件明细缺失/合计不符 ⇒ 整单元撤销。
                if (!CommitSharedSupplyReservations(
                        request, scheduleResult, result.RepairedTasks, constraints, unitDemandKey, unitReservations,
                        unitReservationDetails, out var reservationRefusal))
                {
                    unitTx.Rollback(resourceOccupancy, constraints.ProductTimeline, scheduleResult.ScheduledTasks);
                    constraints.TraceNotes.Add(new SolveTraceNote
                    {
                        Key = demandKey ?? string.Empty,
                        ReasonCode = "K06_UNIT_REJECTED",
                        Level = "Warning",
                        Message = $"批 `{unitBatchKey}` 共享供给预留明细不完整，本单元整体撤销：{reservationRefusal}"
                    });
                    continue;
                }

                repairedBatchCount++;
                result.RepairedTasks.AddRange(repairedTasks);

                // ── 2026-10-28（跨物料越序真因）：修复出的 Task 必须回灌 `demandCompletion` ──
                //   原实现 `demandCompletion` 只在本方法开头由 `scheduleResult.ScheduledTasks` **建一次**、
                //   整段循环不刷新 ⇒ 本需求修复出的 Task（更晚的 End）对**后继父件**不可见，
                //   父件在 `GetDynamicMaterialFloor` 里读到的是「子件修复之前」的旧完成时间
                //   ⇒ 正排按过早下界开工 ⇒ 跨物料越序（Phase5 校验一票打成 FinalTask=0）。
                //   与紧随其后的 `continuityCompletionByPI` 同纪律：**只取 max、单调不减**，
                //   不存在把任何时间提前的可能，故不降低任何已排目标。
                //   ⚠ 定性口径（0号位 2026-10-28《R07R08_致1号位更正回复_v1.1_20261028.md》第 5 条）：
                //     本段是「**机理可疑、待 Run 证因果**」的整改 —— 它消除的是一条**可达的**陈旧读路径
                //     （隔离用例 `CrossMaterialPhase4RepairFloorTests` 可证：去掉本段即父件提前）；
                //     但 PV190 run 的现场失败**已查明不是它**（真因是合批延长，见
                //     `CrossMaterialMergeFloorTests`）。故**不得**据此宣称已修好任何实跑缺陷。
                //   键域：`SourceDraftId == LogicalDemandKey`（`PhaseTwoInitialScheduler.cs:4851`/`:6375`），
                //   与 `GetDynamicMaterialFloor` 的查表键同域（`PhaseTwoInitialScheduler.cs:1538`）。
                foreach (var repairedGroup in repairedTasks.GroupBy(t => t.SourceDraftId))
                {
                    if (string.IsNullOrEmpty(repairedGroup.Key)) continue;
                    var repairedEnd = repairedGroup.Max(t => t.PlannedEndTime);
                    if (!demandCompletion.TryGetValue(repairedGroup.Key, out var existingCompletion)
                        || repairedEnd > existingCompletion)
                    {
                        demandCompletion[repairedGroup.Key] = repairedEnd;
                    }
                }

                // ── NEW-P1-01（0号位 2026-10-09《APS_V1_4_20261009.md》§三）：**Phase4 修复批亦须留批级方向痕** ──
                //   复审判词（成立）：Phase2 只在**有胜出候选**时登记 `ResolvedBatchDirections`；未落定批
                //   （所有 Routing 试排均不成功）无方向留痕，Phase4 修复出的 Task 虽带批键却查不到批级方向
                //   ⇒ Phase5 回落需求级/Run 级 ⇒ 可能误动或误锁该批。
                //   **不变量（代码可证）**：Phase4 的**全部**放置路径都是**正排** —— 两处逐批修复循环
                //   （`RepairWithPropagation` / `RepairUnscheduledDemands`）均经 `TryResourceSwitch` 以
                //   `earliestStart` 为下界、只调 `FindForwardSlot`（本文件放置调用 `:319`/`:1105`/`:1569` 全为
                //   `FindForwardSlot`，**无任何倒排/交期锚定路径**）⇒ 修复批的**实际落定方向唯一且恒为
                //   `FORWARD`**。故此处登记**本批实际方向**（可追溯到本批键），而非回落猜测。
                //   已落定批不在修复单元内（`ExpandRepairUnits` 只取 `FailedExecutionBatches`）⇒ `TryAdd`
                //   保证不覆盖 Phase2 的既有登记（零回归）。
                //   ⚠ 不得改变冻结的 Route/Path/批身份：取图走 `TryGetBatchRoutingGraph(unitBatchKey, ...)`
                //      （批键 → 本批路径 → 需求固定路径 → 唯一那条），本处只登记方向、不动任何身份字段。
                constraints.ResolvedBatchDirections.TryAdd(unitBatchKey, SchedulingDirectionResolver.Forward);

                // P0-08：修复出连续份额时登记完成时间，供后续同 PI 自由份额做下界。
                if (unitDemand.IsContinuation && !string.IsNullOrEmpty(unitDemand.ProductionInstructionNo))
                {
                    var repairEnd = repairedTasks.Max(t => t.PlannedEndTime);
                    if (!continuityCompletionByPI.TryGetValue(unitDemand.ProductionInstructionNo!, out var existingEnd) || repairEnd > existingEnd)
                        continuityCompletionByPI[unitDemand.ProductionInstructionNo!] = repairEnd;
                }

                // 更新资源占用
                foreach (var task in repairedTasks)
                {
                    // 非资源 Task（ResourceId=NULL）不占资源，跳过登记
                    if (task.ResourceId is not int ridRep) continue;
                    if (!resourceOccupancy.ContainsKey(ridRep))
                    {
                        resourceOccupancy[ridRep] = new List<TimeWindow>();
                    }
                    // P0-02 口径：Task 占用从 Setup 起点算起（与 BuildResourceOccupancy 及移除口径一致）。
                    // 旧写法用 PlannedStartTime（加工起点）会漏登 Setup 那一段，导致后续 Task 被排进本 Task 的 Setup 窗口。
                    var occStart = task.PlannedStartTime.AddMinutes(-(double)task.SetupTime);
                    AddOccupancyWindowSorted(resourceOccupancy, ridRep, new TimeWindow(occStart, task.PlannedEndTime));
                }

                PhaseFourOverlapDiag.Check("P4_UNSCHED_UNIT", resourceOccupancy, repairedTasks,
                    $"demand={demandKey} unit={unitBatchKey}");

                // 待办（原 TODO P6，描述已按 v1.2 更新）：本修复路径的 Setup 邻接关系重算。
                // 现状：Setup 由 TryResourceSwitch → FindSlotWithDynamicSetup 在放置时解析（含时间线邻接前产品的规则命中）；
                //       占用登记口径见上方 P0-02 修复（从 Setup 起点算起）。
                // 未覆盖：Task 插入/移动后若时间线上前后邻居的产品关系变化，邻居自身的 Setup 未随之重算
                //       （属有界序列优化范畴；Phase5 夜间 FULL 的 OptimizeSetupSequences 已覆盖 FORWARD 方向）。
                // 注：旧描述「模具/刀具/材质/颜色」属 v1.2 已废止的 SetupAttribute 口径，勿再引用。
            }

            // P0-03：需求级成功条件 = **所有未落定批全部修复成功**（不是「任一批修出」）。
            if (repairedBatchCount < repairUnits.Count)
            {
                result.StillUnscheduledKeys.Add(demandKey);
            }

            // 台账预留已在每个成功单元内 `CommitSharedSupplyReservations` 逐条提交（v2.21 §3.1-3）；
            // 失败单元不提交，需求级不再按全边剩余量二次记账。
        }

        return result;
    }

    /// <summary>
    /// 识别不可移动任务。
    /// 文档：§四 4.8 ImmovableFacts
    /// P1-05：internal static 供 Phase5 Gap Compaction 复用（同一套不可移动语义，不另建）。
    ///
    /// ⚠ **2026-10-13 就地更正（原标题写「Execution/Firm/Frozen/Protection」= 4 来源，与实现不符）**：
    ///   本方法**唯一**来源 = <c>request.ExecutionConstraints</c>（**契约①**，锁物理位置）。逐项说明：
    ///   <list type="bullet">
    ///     <item><b>Frozen（窗口层 ＋ 执行事实）</b> ⇒ **经契约①进入**。2号位 <c>ExecutionConstraintProjector</c>
    ///       <c>:217-219</c> 自证：「1号位 消费端实查：<c>IdentifyImmovableTasks</c> 的**唯一**来源就是
    ///       <c>request.ExecutionConstraints</c>……没有独立的 <c>immovableTasks</c> 入参」。⇒ 本方法无需为
    ///       窗口层另开入口。</item>
    ///     <item><b>Firm</b> ⇒ **明确不入**。<c>PM回复0923-1</c> §三.2 逐字「**Firm 不是锁。Firm 不是不可移动。**」
    ///       ⇒ Firm 走**契约②**只作通报（见下条），**不得**据以禁移。</item>
    ///     <item><b>Protection（契约② <c>request.OrderProtections</c>）</b> ⇒ **只通报、不约束**。
    ///       <c>DomainSolveRequest.cs:643</c> 逐字：「**只通报、不约束**：1号位 **不得**据此禁止移动任何 Task」
    ///       （2026-10-29 校正：原引 <c>:409</c> 已漂移，该行现为 <c>Parameters</c> 属性）；
    ///       <c>OrderProtectionType.Frozen</c> 自述「本类型在**契约② 里只作事实通报**；其**物理位置保护**由
    ///       **契约①**（同订单 Task 的 <c>ExecutionConstraint</c>）承担」。⇒ **本方法刻意不新增
    ///       <c>OrderProtection</c> 来源**（2号位 已于 2026-10-13 落契约②生产端，见 <c>PeggingOrchestrator.cs:421</c>）。</item>
    ///   </list>
    ///   【历史项已关闭】2026-09-23《订单保护事实载体_2号位致1号位_收敛回执》§六 曾拟「<c>IdentifyImmovableTasks</c>
    ///   新增 <c>OrderProtection</c> 来源」并约「同批联调」；该项已被 **2026-10-13 契约①／②分工**取代
    ///   （Frozen 的物理保护归契约①）⇒ **不再执行**，非漏做。
    /// </summary>
    internal static HashSet<string> IdentifyImmovableTasks(
        DomainSolveRequest request,
        List<FinalTaskDraft> scheduledTasks)
    {
        var immovable = new HashSet<string>();

        // 从ExecutionConstraints识别不可移动任务
        foreach (var constraint in request.ExecutionConstraints)
        {
            // ExecutionConstraint包含：已执行、Firm、Frozen、锁定资源/时间
            // 当前简化实现：所有ExecutionConstraint标记的任务都视为不可移动
            // 第13轮P0-02修复：immovable集合统一存放FinalDraftId，不混放DraftId
            // DraftId 负责关联 SourceDraft/Demand（即 FinalTaskDraft.SourceDraftId）
            // TaskKey 负责稳定Task键（跨轮次识别同一Task，若等于 FinalDraftId 则精确命中）

            // 1) DraftId → SourceDraftId → FinalDraftId（该Demand对应的全部已排Task）
            if (!string.IsNullOrEmpty(constraint.DraftId))
            {
                foreach (var task in scheduledTasks.Where(t => t.SourceDraftId == constraint.DraftId))
                {
                    immovable.Add(task.FinalDraftId);
                }
            }

            // 2) TaskKey → 精确匹配 FinalDraftId
            if (!string.IsNullOrEmpty(constraint.TaskKey))
            {
                var matchedByTaskKey = scheduledTasks.FirstOrDefault(t =>
                    t.FinalDraftId == constraint.TaskKey);

                if (matchedByTaskKey != null)
                {
                    immovable.Add(matchedByTaskKey.FinalDraftId);
                }
            }
        }

        return immovable;
    }

    /// <summary>
    /// 构建资源占用图
    /// P0-06修复：重建occupancy时也要加入ExternalDomain ResourceBlocks
    /// P1-05：internal static 供 Phase5 Gap Compaction 复用。
    /// </summary>
    /// <summary>
    /// **带产品身份的占用表**（0号位 v2.16 §K07）：窗口与
    /// <see cref="BuildResourceOccupancy"/> 同口径（起点含 Setup、零时长窗不登记、含外域阻挡），
    /// 另带 `MaterialId` / `TaskId`，供两侧 Setup 逐候选重评价。
    /// <para>外域阻挡无产品身份 ⇒ `MaterialId = null`（该侧 Setup 不判定，不猜）。</para>
    /// </summary>
    internal static Dictionary<int, List<SlotOccupancyEntry>> BuildOccupancyEntries(
        IReadOnlyList<FinalTaskDraft> tasks,
        ConstraintContext constraints)
    {
        var map = new Dictionary<int, List<SlotOccupancyEntry>>();

        List<SlotOccupancyEntry> Bucket(int resourceId)
        {
            if (!map.TryGetValue(resourceId, out var list))
            {
                map[resourceId] = list = new List<SlotOccupancyEntry>();
            }
            return list;
        }

        foreach (var task in tasks)
        {
            if (task?.ResourceId is not int rid) continue;
            var start = task.PlannedStartTime.AddMinutes(-(double)task.SetupTime);
            if (task.PlannedEndTime <= start) continue;   // 零时长窗不登记（同 BuildResourceOccupancy）

            Bucket(rid).Add(new SlotOccupancyEntry
            {
                Window = new TimeWindow(start, task.PlannedEndTime),
                MaterialId = task.MaterialId,
                TaskId = task.FinalDraftId
            });
        }

        foreach (var kvp in constraints.ResourceBlocks)
        {
            foreach (var block in kvp.Value)
            {
                Bucket(kvp.Key).Add(new SlotOccupancyEntry
                {
                    Window = new TimeWindow(block.StartTime, block.EndTime),
                    MaterialId = null,
                    TaskId = null
                });
            }
        }

        foreach (var list in map.Values)
        {
            list.Sort(static (x, y) => x.Window.Start.CompareTo(y.Window.Start));
        }

        return map;
    }

    internal static Dictionary<int, List<TimeWindow>> BuildResourceOccupancy(
        List<FinalTaskDraft> tasks,
        ConstraintContext constraints)
    {
        var occupancy = new Dictionary<int, List<TimeWindow>>();

        foreach (var task in tasks)
        {
            // 非资源 Task（ResourceId=NULL）不占资源，跳过
            if (task.ResourceId is not int ridOcc) continue;
            if (!occupancy.ContainsKey(ridOcc))
            {
                occupancy[ridOcc] = new List<TimeWindow>();
            }

            // 第4轮Setup修复：PlannedStartTime是加工开始时间（Setup之后），资源占用需从Setup开始
            var occupancyStart = task.PlannedStartTime.AddMinutes(-(double)task.SetupTime);

            // ── 2026-11-16（PV 999507 根因）：**零时长窗不得进占用表** ──────────────────
            //   现场：Phase2 交付里 `999507_870296` 是零时长（14:51:14→14:51:14），
            //   与 `999507_848726`（14:51:14→15:36:14）**同起点**。两条都进表后，
            //   该资源的 `End` 序列变成 `…14:51:14, 15:36:14, 14:51:14…` ⇒ **End 单调被打破**
            //   ⇒ `FindFirstAvailableSlot` 的「二分 + 靠 End 回退」会停在零时长窗上，
            //     把前面那个真正挡住时间的 45 分钟窗整个跳过
            //   ⇒ Phase4 把新任务排进 45 分钟窗内部（实测 14:52:36→14:59:46）
            //   ⇒ Phase5 硬校验判同资源冲突，整份 FinalTask 清空（Success=False）。
            //   零时长 Task 不消耗任何时间，对占用表零贡献；Phase5 校验本身也排除零时长窗。
            if (task.PlannedEndTime <= occupancyStart) continue;

            occupancy[ridOcc].Add(
                new TimeWindow(occupancyStart, task.PlannedEndTime));
        }

        // P0-06修复：加入ExternalDomain ResourceBlocks阻挡
        foreach (var kvp in constraints.ResourceBlocks)
        {
            int resourceId = kvp.Key;
            if (!occupancy.ContainsKey(resourceId))
            {
                occupancy[resourceId] = new List<TimeWindow>();
            }

            foreach (var block in kvp.Value)
            {
                occupancy[resourceId].Add(new TimeWindow(block.StartTime, block.EndTime));
            }
        }

        // ── 2026-11-16：**统一排序一次**，恢复「按 `Start` 升序」不变式 ──────────────
        //   为什么要补这一步：`PhaseTwoInitialScheduler.FindFirstAvailableSlot` 的**二分跳段**
        //   依赖该不变式（见 `AddOccupancyWindow` 注释「列表按 Start 升序」）。
        //   而本方法是**按 `tasks` 列表顺序**追加的，任务顺序不保证按开工时间 ⇒ 表可能乱序
        //   ⇒ 二分跳段会**跳过实际冲突的窗** ⇒ 排出同资源重叠。
        //   （PV 999507 固定输入实测：Phase2 输出 0 重叠；Phase4 之后 1 重叠；Phase5 压实前后不变。
        //     差异就在本方法 + 下方 Phase4 增量写入这两条裸 `.Add()` 路径。）
        //   用一次 `Sort` 而不是逐条有序插入：O(W log W) << O(W²)，且本方法每次 Run 只调一次。
        foreach (var windows in occupancy.Values)
        {
            windows.Sort(static (x, y) => x.Start.CompareTo(y.Start));
        }

        return occupancy;
    }

    /// <summary>
    /// 2026-11-16：占用表**有序写入**（复用 Phase2 的唯一有序写入点 <c>AddOccupancyWindow</c>）。
    ///
    /// <para><b>零时长窗一律不登记</b>：零时长 Task 不消耗时间，进表反而会打破「<c>End</c> 单调」，
    /// 让 <c>FindFirstAvailableSlot</c> 的二分回退停在它上面、把前面真正挡住时间的窗整个跳过
    /// （PV 999507 现场根因，见 <see cref="BuildResourceOccupancy"/> 处注释与
    /// <c>PhaseFourZeroLengthOccupancyTests</c>）。</para>
    ///
    /// <para>本方法**只保证有序与不含零时长窗**，不改任何判定与时间取值。</para>
    /// </summary>
    /// <summary>
    /// 2026-11-20（本号位）**失败尝试的回滚日志**：只服务于「失败批候选路径逐条重试」。
    ///
    /// <para><b>为什么必须回滚</b>：`TryResourceSwitchOnGraph` 在前几道工序落下后会写占用表与产品时间线；
    ///   若后一道工序排不下而整体返回空表，那些写入**不会自动消失**。单路径时代这条路径原本就存在
    ///   （失败的修复单元留下幽灵占用）；一旦改成"多条候选路径逐条重试"，幽灵占用会直接让**后一条路径**
    ///   看到假冲突 ⇒ 必须撤干净再试下一条。</para>
    ///
    /// <para><b>回滚范围（如实声明边界）</b>：</para>
    /// <list type="number">
    ///   <item>本次写入占用表的新窗（`AddedOccupancy`）——按 (Start, End) **精确等值**定位后移除；</item>
    ///   <item>本次写入产品时间线的登记（`Placed`）——按既有 `Remove(resourceId, occEnd, materialId)` 撤回；</item>
    ///   <item><b>不撤</b>：R08 后继 Setup 变大的「窗口起点前移」——该改动只会让窗**更长**（更保守地挡住别人），
    ///     不会造成重叠；且只在已放下一道 Task 之后才发生，机率极低。宁可多挡，绝不假装空闲。</item>
    /// </list>
    /// <para>单路径路径（`rollback == null`）行为与旧实现**逐字一致** —— 这里只是可选日志。</para>
    /// </summary>
    internal sealed class RepairRollbackJournal
    {
        private readonly List<(int ResourceId, TimeWindow Window)> _added = new();
        private readonly List<(int ResourceId, DateTime OccEnd, int MaterialId)> _placed = new();

        public void AddedOccupancy(int resourceId, TimeWindow window)
        {
            _added.Add((resourceId, window));
            AddedStarts.Add((resourceId, window.Start));
        }

        /// <summary>
        /// 2026-11-27（0号位 v1.7 §C「失败重试不能总选同一劣质位置」）：
        /// 本日志里**落过地的 (ResourceId, 占用起点)**。调用方在重试时把它当「已否决位置」传入，
        /// 让重试跳过同一台设备的同一落点、改试别的合法资源/窗口。只读快照，不参与回滚。
        /// </summary>
        public HashSet<(int ResourceId, DateTime Start)> AddedStarts { get; } = new();

        /// <summary>本日志登记过的占用窗（只读快照，供事务提交前校验把自己排除，避免自撞）。</summary>
        internal IReadOnlyList<(int ResourceId, TimeWindow Window)> AddedWindows => _added;

        public void Placed(int resourceId, DateTime occEnd, int materialId) => _placed.Add((resourceId, occEnd, materialId));

        public void Rollback(Dictionary<int, List<TimeWindow>> occupancy, ResourceProductTimeline timeline)
        {
            for (var i = _added.Count - 1; i >= 0; i--)
            {
                var (resourceId, window) = _added[i];
                if (occupancy.TryGetValue(resourceId, out var windows))
                {
                    // 2026-12-12（0号位 v1.8 I-3）：**按次数撤销**——每登记一次只移除**一个**同值窗。
                    //   旧写法 `RemoveAll` 会把别的来源的同值窗一并删掉（回滚按值多删）。
                    //   占用表按 Start 升序；同值窗删哪一条都一样，从尾部找第一个匹配即可。
                    for (var w = windows.Count - 1; w >= 0; w--)
                    {
                        if (windows[w].Start == window.Start && windows[w].End == window.End)
                        {
                            windows.RemoveAt(w);
                            break;
                        }
                    }
                }
            }

            for (var i = _placed.Count - 1; i >= 0; i--)
            {
                var (resourceId, occEnd, materialId) = _placed[i];
                timeline.Remove(resourceId, occEnd, materialId);
            }

            _added.Clear();
            _placed.Clear();
        }
    }

    internal static void AddOccupancyWindowSorted(
        Dictionary<int, List<TimeWindow>> occupancy,
        int resourceId,
        TimeWindow window)
    {
        if (!occupancy.ContainsKey(resourceId))
        {
            occupancy[resourceId] = new List<TimeWindow>();
        }

        if (window.End <= window.Start) return;

        PhaseTwoInitialScheduler.AddOccupancyWindow(occupancy, null, resourceId, window);
    }

    /// <summary>
    /// P0-03：把需求展开成**执行批修复单元**（本批键 + 批级需求）。
    ///
    /// 局部修复的基本单位 = **执行批**（0号位 (7).md §六）：Phase2 登记了几批就修几批，
    ///   每批带**本批数量**（<see cref="PhaseTwoInitialScheduler.CloneDemandWithBatchQty"/>，其余字段全量逐字拷贝）
    ///   与**本批键** —— 不得用整份需求数量重建，不得把 Batch-002 写回 Batch-001 的键。
    ///
    /// **P0-03 整改（0号位 2026-10-08《未命名的Markdown文件 (1)(1).md》§六 / §十一-2）**：
    ///   修复单元**只取「未落定执行批」**（<see cref="InitialScheduleResult.FailedExecutionBatches"/>）——
    ///   Phase2 已成功落定的前序批**禁止**重新展开（否则同一批键产出第二套完整链 ⇒ 重复生产）。
    ///   未登记失败批（Phase2 未及形成该需求 / 单批回落 / 非批失败类未排）⇒ 回落既有口径，与升维前逐字一致。
    /// </summary>
    /// <summary>
    /// 测试钩子：直接跑 <see cref="ExpandRepairUnits"/>（**逐字同一份实现**），
    /// 供「已落定批不得再展开」的守卫语义单测使用 —— 与 `CheckTaskDependenciesForTest` 同一纪律。
    /// </summary>
    internal static IReadOnlyList<(string BatchKey, LogicalProductionDemand Demand)> ExpandRepairUnitsForTest(
        LogicalProductionDemand demand,
        InitialScheduleResult scheduleResult,
        ConstraintContext constraints,
        // 0号位 v1.47 §4.1：true = 走生产用的「按需求×批复用索引」路径；
        //   false（默认）= 旧「本需求原地扫全域」路径。两者结果必须逐字一致。
        bool useSharedIndex = false)
        => ExpandRepairUnits(demand, scheduleResult, constraints,
            useSharedIndex ? new DemandBatchIndex(scheduleResult.ScheduledTasks) : null);

    /// <summary>
    /// 0号位 v2.23 §3.3：某执行批的**真实剩余量**与「是否已完整落定」。
    ///
    /// <para>完整性判据：该批**每一道必要工序**都已排产，且各道的最小完成量 ≥ 批净量。
    /// 多 OP 不能直接 `Σ Task.Quantity` —— 同一批数量会在每道工序各出现一次，求和必然重复计数。</para>
    ///
    /// <para>都是按**路由图的必要 OP 集**逐道判（0号位 v1.47 §4.1）：图缺失/空图 ⇒ 不可判；
    /// 同 OP 多笔 ⇒ 按真实执行身份（<see cref="SharedSupplyLedger.TrySumIndependentPieces"/>）
    /// 判可证独立，否则也不可判（0号位 v2.29 §2.2）—— 不再有「按已出现 OP 取最小」的回落。</para>
    /// </summary>
    /// <summary>执行批的完成判定（0号位 v1.47 §4.1）。</summary>
    internal enum BatchCompletion
    {
        /// <summary>每道必要 OP 都达到本批计划量。</summary>
        Complete,

        /// <summary>未完成，且剩余量**可算** ⇒ 可修。</summary>
        Remaining,

        /// <summary>
        /// **不可判**：① 路由图不可解析（或为空图）⇒ 无法证明完整，也不能盲修整批（会造成重复）；
        /// ② 同 OP 多笔但**无独立生产身份证据** ⇒ 合法分片与重复登记在 Task 载体上同形，
        /// 取 max 会重复生产、取 sum 会少生产（0号位 v2.29 §2.2「缺证据诚实不可判，不猜」）。
        /// 0号位 v1.47 §4.1 逐字：「图缺失不可证明完整也不能盲修整批造成重复；**局部不可判、保留合法事实**」。
        /// </summary>
        Undecidable
    }

    /// <summary>
    /// 测试钩子：直接跑 <see cref="BatchRemainingQty"/>（逐字同一份实现），
    /// 供「同 OP 多笔 ⇒ 不可判」这类**状态级**断言使用 —— 只看「有没有修复单元」
    /// 无法区分「判完整」与「不可判」（两者都不产单元），会假通过。
    /// </summary>
    internal static (BatchCompletion State, decimal Remaining) BatchRemainingQtyForTest(
        LogicalProductionDemand demand,
        ConstraintContext constraints,
        string batchKey,
        decimal plannedQty,
        IReadOnlyList<FinalTaskDraft> batchTasks)
        => BatchRemainingQty(demand, constraints, batchKey, plannedQty, batchTasks);

    private static (BatchCompletion State, decimal Remaining) BatchRemainingQty(
        LogicalProductionDemand demand,
        ConstraintContext constraints,
        string batchKey,
        decimal plannedQty,
        IReadOnlyList<FinalTaskDraft> batchTasks)
    {
        if (plannedQty <= 0m) return (BatchCompletion.Complete, 0m);
        if (batchTasks.Count == 0) return (BatchCompletion.Remaining, plannedQty);

        decimal landed;
        var requiredOps = ResolveRequiredOperations(demand, constraints, batchKey);

        // ── 0号位 v1.47 §4.1（2026-12-09）：**图缺失 ≠ 完整** ──
        //   原文：「无图仅已出现 OP 分组取最小，**无法知道未出现的必要 OP，仍可能直接判 complete**。
        //   反例：另一必要 OP 完全缺失、图无法解析，现只有一个 10 的 Task 会被判完整。」
        //   「图缺失不可证明完整，也不能盲修整批造成重复；**局部不可判、保留合法事实**。」
        //   ⇒ 既不算 Complete（不可证明），也不给 Remaining（盲修会重复）—— 现有 Task 原样保留。
        if (requiredOps is null || requiredOps.Count == 0)
        {
            return (BatchCompletion.Undecidable, 0m);
        }

        {
            landed = decimal.MaxValue;
            foreach (var (stage, op) in requiredOps)
            {
                // ── 0号位 v2.29 §2.2（2026-12-09）：同 OP 多笔的判据 = **真实执行身份**，不是 sum/max/时段 ──
                //   两条冻结裁决把另外两种数字都堵死了：
                //     · v2.24 §4.1：合法分片 4+6 **不得取 max**（会把做完 10 说成 6 ⇒ 重复修 4）；
                //     · v2.29 §2.2：也**不得裸 sum 后封顶**（重复登记 4+4 会虚报 8）——
                //       原话「不得仅按 max/min/sum 或时段判断」「缺证据诚实不可判，不猜」。
                //   ⇒ 同 OP 多笔且**无独立生产身份证据**时，唯一诚实的出口是**不可判**：
                //     不以 max 少算（重复生产），也不以 sum 多算（少生产），保留既有 Task 原样。
                //   身份判据与供给时间线**同一份实现**（`SharedSupplyLedger.TrySumIndependentPieces`），
                //   本合同不另写第二套，避免两处口径分叉。
                var opPieces = new List<FinalTaskDraft>();
                foreach (var t in batchTasks)
                {
                    if (t is null) continue;
                    if (!string.Equals(t.OperationCode, op, StringComparison.Ordinal)) continue;
                    if (stage is not null && !string.Equals(t.StageCode, stage, StringComparison.Ordinal)) continue;
                    opPieces.Add(t);
                }

                if (!SharedSupplyLedger.TrySumIndependentPieces(opPieces, out var landedForOp))
                {
                    // 同物理批 + 同/缺 Stage 执行批键 ⇒ 合法分片与重复登记在 Task 载体上同形，
                    //   无法证明是两次独立生产 ⇒ **局部不可判、保留合法事实**（不生成修复单元）。
                    return (BatchCompletion.Undecidable, 0m);
                }

                if (landedForOp > plannedQty) landedForOp = plannedQty;
                if (landedForOp < landed) landed = landedForOp;
            }
            if (landed == decimal.MaxValue) landed = 0m;
        }

        var remaining = plannedQty - landed;
        if (remaining <= 0.0001m) return (BatchCompletion.Complete, 0m);
        return (BatchCompletion.Remaining, remaining);
    }

    /// <summary>
    /// 解析某批的**必要工序集**：优先本批已选路径，其次需求已选路径，最后需求自述路径；
    /// 路由图缺失 / 路径不可解析 ⇒ 返回 <c>null</c>（调用方走保守回落）。
    /// </summary>
    private static List<(string? Stage, string Op)>? ResolveRequiredOperations(
        LogicalProductionDemand demand,
        ConstraintContext constraints,
        string batchKey)
    {
        if (!constraints.RoutingGraphs.TryGetValue(demand.MaterialId, out var byPath) || byPath.Count == 0)
        {
            return null;
        }

        RoutePathKey? path = null;
        if (!string.IsNullOrEmpty(batchKey)
            && constraints.ChosenBatchRoutePaths.TryGetValue(batchKey, out var batchPath))
        {
            path = batchPath;
        }
        else if (!string.IsNullOrEmpty(demand.LogicalDemandKey)
                 && constraints.ChosenRoutePaths.TryGetValue(demand.LogicalDemandKey, out var demandPath))
        {
            path = demandPath;
        }
        else if (!string.IsNullOrEmpty(demand.RouteCode) && demand.PathId is int pathId)
        {
            path = RoutePathKey.Of(demand.RouteCode!, pathId);
        }

        if (path is null || !byPath.TryGetValue(path.Value, out var graph) || graph is null)
        {
            return null;
        }

        var result = new List<(string? Stage, string Op)>();
        foreach (var node in graph.Operations.Values)
        {
            if (node is null || string.IsNullOrEmpty(node.OperationCode)) continue;
            result.Add((node.StageCode, node.OperationCode));
        }
        return result;
    }

    /// <summary>
    /// 旧路径：为本需求原地扫一遍全域 Task 建索引（`DemandBatchIndex` 不可用时的回落）。
    /// 与 `DemandBatchIndex.ForDemand` 语义逐字一致，改任何一边都要同步另一边。
    /// </summary>
    private static Dictionary<string, List<FinalTaskDraft>> BuildDemandBatchIndexLocal(
        List<FinalTaskDraft> scheduledTasks,
        string? demandKey)
    {
        var tasksByBatch = new Dictionary<string, List<FinalTaskDraft>>(StringComparer.Ordinal);
        foreach (var t in scheduledTasks)
        {
            if (t is null) continue;
            if (!string.Equals(t.SourceDraftId, demandKey, StringComparison.Ordinal)) continue;
            if (string.IsNullOrEmpty(t.ExecutionBatchDraftKey)) continue;
            if (!tasksByBatch.TryGetValue(t.ExecutionBatchDraftKey!, out var list))
            {
                tasksByBatch[t.ExecutionBatchDraftKey!] = list = new List<FinalTaskDraft>();
            }
            list.Add(t);
        }
        return tasksByBatch;
    }

    private static IReadOnlyList<(string BatchKey, LogicalProductionDemand Demand)> ExpandRepairUnits(
        LogicalProductionDemand demand,
        InitialScheduleResult scheduleResult,
        ConstraintContext constraints,
        // 0号位 v1.47 §4.1：**按 Run/阶段维护真实批索引复用** —— 传了就复用，不传仍走
        //   「本需求原地扫一遍」的旧路径（行为逐字一致，供 ForTest 与未接线调用方使用）。
        DemandBatchIndex? batchIndex = null)
    {
        // 0号位 v2.23 §3.3：**按需求局部索引**本需求的 Task，不做全域 `ScheduledTasks` 扫描。
        //   2026-12-09（v1.47 §4.1）：改由 `DemandBatchIndex` 跨需求复用，避免每需求一次全域扫描。
        var tasksByBatch = batchIndex is not null
            ? batchIndex.ForDemand(demand.LogicalDemandKey)
            : BuildDemandBatchIndexLocal(scheduleResult.ScheduledTasks, demand.LogicalDemandKey);

        // P0-03：优先按「未落定执行批」展开 —— 已成功批**不在此表**，因此不会被重复修复。
        var unsettled = scheduleResult.FailedExecutionBatches
            .Where(f => string.Equals(f.LogicalDemandKey, demand.LogicalDemandKey, StringComparison.Ordinal))
            .OrderBy(f => f.Ordinal)
            .ToList();

        if (unsettled.Count > 0)
        {
            // 0号位 v2.23 §3.3「需核与已落定交集如何裁决」：登记为失败、但**已被证明完整落定**的批
            //   不再生成修复单元（完整落定优先于失败登记）；部分落定的按**真实剩余量**修，不整批重来。
            var units = new List<(string BatchKey, LogicalProductionDemand Demand)>();
            foreach (var f in unsettled)
            {
                var tasks = tasksByBatch.TryGetValue(f.ExecutionBatchDraftKey, out var list)
                    ? (IReadOnlyList<FinalTaskDraft>)list
                    : Array.Empty<FinalTaskDraft>();
                var (completion, remaining) = BatchRemainingQty(
                    demand, constraints, f.ExecutionBatchDraftKey, f.BatchQty, tasks);
                // 只有「确实未完成且剩余可算」才修；Complete 与 **Undecidable**（图缺失）都跳过。
                if (completion != BatchCompletion.Remaining || remaining <= 0m) continue;

                var process = f.BatchQty > 0m ? f.BatchPlannedProcessQty * remaining / f.BatchQty : f.BatchPlannedProcessQty;
                units.Add((f.ExecutionBatchDraftKey,
                    PhaseTwoInitialScheduler.CloneDemandWithBatchQty(demand, remaining, process)));
            }

            if (units.Count > 0) return units;
        }

        if (constraints.ExecutionBatchPlans.TryGetValue(demand.LogicalDemandKey, out var plans) && plans.Count > 0)
        {
            // ── 0号位 v2.22 §3.2 / v2.23 §3.3：**已完整落定批不得再展开，部分落定只修剩余量** ──
            //   旧判据是「任一 ScheduledTask 带该批键 ⇒ 整批算落定」，既不证明该批所有必要工序
            //   都已排产，也不能处理「只落了一部分」。现按每批的真实完成量计算剩余量：
            //   完整 ⇒ 跳过；部分 ⇒ 只修 `批净量 − 已完成量`；未落定 ⇒ 修整批（零回归）。
            var pendingPlans = new List<(string BatchKey, decimal Net, decimal Process)>();
            foreach (var plan in plans)
            {
                var tasks = tasksByBatch.TryGetValue(plan.BatchKey, out var list)
                    ? (IReadOnlyList<FinalTaskDraft>)list
                    : Array.Empty<FinalTaskDraft>();
                var (completion, remaining) = BatchRemainingQty(
                    demand, constraints, plan.BatchKey, plan.NetOutputQty, tasks);
                if (completion != BatchCompletion.Remaining || remaining <= 0m) continue;

                var process = plan.NetOutputQty > 0m
                    ? plan.PlannedProcessQty * remaining / plan.NetOutputQty
                    : plan.PlannedProcessQty;
                pendingPlans.Add((plan.BatchKey, remaining, process));
            }

            if (pendingPlans.Count == 0)
            {
                return Array.Empty<(string BatchKey, LogicalProductionDemand Demand)>();
            }

            if (pendingPlans.Count == 1)
            {
                // 单批：数量与需求一致时用原实例（零回归）。
                // ── 0号位 v1.7 Q4 / N-05（2026-11-19）：被 PI/Stage 合法上限**截断**过的需求，
                //    批方案数量 < 原需求净量 ⇒ 必须按**截断后的批数量**修复，否则一次局部修复就突破法定上限。
                var singlePlan = pendingPlans[0];
                return new[]
                {
                    (singlePlan.BatchKey,
                     singlePlan.Net == demand.NetOutputQty
                         ? demand
                         : PhaseTwoInitialScheduler.CloneDemandWithBatchQty(
                             demand, singlePlan.Net, singlePlan.Process))
                };
            }

            return pendingPlans
                .Select(p => (p.BatchKey,
                    PhaseTwoInitialScheduler.CloneDemandWithBatchQty(demand, p.Net, p.Process)))
                .ToList();
        }

        // ── 0号位 v1.7（2026-11-19）：无批方案的回落单元同样不得产出小数执行批 ──
        //   第二类（原生小数、非续作）⇒ 执行量 `ceil(Q_raw)`（一次圆整）；
        //   原需求净量登记进 `RawBatchNetByExecutionBatchKey`，供 Phase5 需求份额仍按 Q_raw 闭合。
        var fallbackKey = PhaseTwoInitialScheduler.ExecutionBatchKey(demand.LogicalDemandKey);
        var fallbackDemand = demand;
        if (!demand.IsContinuation && demand.NetOutputQty > 0m)
        {
            var execQty = demand.NetOutputQty == decimal.Truncate(demand.NetOutputQty)
                ? demand.NetOutputQty
                : decimal.Ceiling(demand.NetOutputQty);
            if (execQty != demand.NetOutputQty)
            {
                var scaledProc = demand.PlannedProcessQty * execQty / demand.NetOutputQty;
                fallbackDemand = PhaseTwoInitialScheduler.CloneDemandWithBatchQty(demand, execQty, scaledProc);
            }
            constraints.RawBatchNetByExecutionBatchKey[fallbackKey] = demand.NetOutputQty;
        }

        // ── 2026-11-26（0号位 v1.8 §2.1）：**批形成前就被拦下**的需求也要能修 ──
        //   这类需求（如父件因 `P2_CHILD_UNAVAILABLE` 未进批形成）没有失败执行批 ⇒
        //   `ChosenBatchRoutePaths` 无该批、`FailedBatchAttemptedRoutePaths` 也没有；
        //   而 C 桶 `RouteCode/PathId` 常为 null、物料又有多条候选路径 ⇒ 取图必失败 ⇒ 永远修不动。
        //   ⇒ 用本物料**既有候选路径**播种（与 Phase2 候选同源）。
        //   ⚠ 两道守卫（否则会绕过既有安全门禁，实测打红两条用例）：
        //     ① **有锁定事实**（`LockedTasks` 含该 DraftId）⇒ 身份可能不可恢复，**不播种**（Fail Closed）；
        //     ② **非续作且两列皆空** 才播种（RT-002：A/B 续作不得换路径）。
        var hasLock = constraints.LockedTasks.Keys.Any(k =>
            string.Equals(k.DraftId, demand.LogicalDemandKey, StringComparison.Ordinal));
        if (!hasLock
            && !demand.IsContinuation
            && string.IsNullOrEmpty(demand.RouteCode)
            && demand.PathId is null
            && constraints.RoutingGraphs.TryGetValue(demand.MaterialId, out var candidatePaths))
        {
            // ③ 只用**模式合法**的候选路径：`IsOperationPlanningModeInvalid` 的 Path 已被 Phase1
            //    **整条排除**（R2-F ①，输入契约违背）⇒ 不得借播种把它复活（否则会把 Error 降级、并产出
            //    本不该存在的 FinalTask）。
            var legalPaths = candidatePaths
                .Where(kv => !kv.Value.IsOperationPlanningModeInvalid)
                .Select(kv => kv.Key)
                .ToList();
            if (legalPaths.Count > 0)
            {
                constraints.FailedBatchAttemptedRoutePaths[fallbackKey] = legalPaths;
            }
        }

        return new[] { (fallbackKey, fallbackDemand) };
    }

    /// <summary>
    /// 尝试资源切换（换到其他合格资源）
    /// </summary>
    /// <summary>
    /// Phase4 **供给不足**的原因码出口（0号位 2026-10-26 四份整改单 P0 ③「Phase4／5 供给不足补原因码」）。
    ///
    /// 【为什么走 `TraceNotes` 而不是扩契约】沿用既有 `ConstraintContext.TraceNotes` →
    ///   `DomainSolveResult.SolveTraceNotes`（2号位 r13494 已落地载体）。`ReasonCode` 属**决策说明层**，
    ///   **不进冻结 `ReasonCode` 字典**（0号位 Q4 裁决），与 `PHASE5_BREACH_SCOPE` 同一先例 ⇒ 不扩契约。
    ///
    /// 【为什么必须报】旧形态下缺料与「无可用时间槽」「无合格资源」在结果上**完全同形**（该批不出 Task），
    ///   而三者该找的人完全不同：缺料 → 采购/齐套；无槽 → 产能日历；无资源 → 工艺主数据。
    /// </summary>
    private static void ReportPhase4MaterialInsufficient(
        ConstraintContext constraints,
        LogicalProductionDemand demand,
        LogicalProductionDemand unitDemand)
    {
        constraints.TraceNotes.Add(new SolveTraceNote
        {
            Key = demand.LogicalDemandKey,
            ReasonCode = "PHASE4_MATERIAL_INSUFFICIENT",
            Message = $"需求 `{demand.LogicalDemandKey}`（物料 {demand.MaterialId}，"
                      + $"AllocationSequence {unitDemand.AllocationSequence}）"
                      + $"供给累计量不足 `NetOutputQty={unitDemand.NetOutputQty}` "
                      + "⇒ Phase4 局部修复**一个 Task 也没落下**（`TryResourceSwitch` 在物料下界处直接返回空表），"
                      + "该执行批留在 `StillUnscheduledKeys`。"
                      + "**这不是「无可用时间槽」也不是「无合格资源」，是缺料**；供给补齐后需重算。",
            Level = "Warning"
        });
    }

    /// <summary>
    /// R11（2026-10-29）：`MaxRepairAttempts` 接线 —— **诊断阈值，不是硬上限**。
    ///
    /// <para><b>为什么不按硬上限截断</b>：Phase4 的修复尝试单位是**未落定执行批**
    /// （`ExpandRepairUnits`，P0-03）。若「尝试次数」到 `MaxRepairAttempts` 就停，
    /// 剩下的执行批**必然留在未排** ⇒ 直接降目标，撞 0号位「排不下红线」（排到 100 年后也得排下）。
    /// 两条红线冲突时以「不降目标」为准，故本字段按**判别证据**消费：
    /// 超过阈值只留 Warning、不砍尝试，全部单元照旧逐一尝试。</para>
    ///
    /// <para>这样接线仍是真消费（阈值真影响输出：留不留痕、痕里带真实单元数），
    /// 且一旦某个 Run 反复出现该痕，就说明「修复尝试次数」这个治理量在设计层面与排不下红线相抵，
    /// 需要 0号位 裁口径，而不是让求解器悄悄丢任务。</para>
    /// </summary>
    private static void ReportRepairAttemptsThreshold(
        DomainSolveRequest request,
        ConstraintContext constraints,
        string demandKey,
        int repairUnitCount,
        string path)
    {
        int maxRepairAttempts = request.StrategySnapshot.CandidateGuardrail.MaxRepairAttempts;
        if (maxRepairAttempts <= 0 || repairUnitCount <= maxRepairAttempts) return;

        constraints.TraceNotes.Add(new SolveTraceNote
        {
            Key = demandKey,
            ReasonCode = "PHASE4_REPAIR_ATTEMPTS_EXCEEDED",
            Message = $"需求 `{demandKey}`（{path} 路径）有 {repairUnitCount} 个未落定执行批需要修复，"
                      + $"超过 `MaxRepairAttempts={maxRepairAttempts}`。"
                      + "处置：**全部单元照旧逐一尝试**（按硬上限截断会把剩余批留在未排 ⇒ 降目标，撞排不下红线），"
                      + "此处按诊断阈值留痕。若该痕反复出现，说明 `MaxRepairAttempts` 与排不下红线在设计上相抵，需 0号位 裁口径。",
            Level = "Warning"
        });
    }

    /// <summary>
    /// **K07 受控启用：跨资源比较既有合法候选**（0号位 v2.16 §K07「既有合法候选跨资源比较
    /// 及四层目标不能以 K01/K03 待批为由不做」）。
    ///
    /// <para>只读：不写占用、不写产品时间线、不产 Task、不改任何共享状态。
    /// 判据与 P2 同序（P2 是「按优先层全量比较」的既有实现）：</para>
    /// <list type="number">
    ///   <item>按期 &gt; 不按期（`EffectiveDueJudgementBound`，G3 裁决）；</item>
    ///   <item>同为按期：显式偏好/锚点 &gt; 普通；再按 Eligibility Priority 层（小者优先）；再按候选完成更早；</item>
    ///   <item>都不按期：完成更早优先；同刻再按显式偏好、Priority 层；</item>
    ///   <item>完全相同 ⇒ 保留偏好序靠前者（`eligibleResources` 已由 `OrderResourcesByPreference` 排过）。</item>
    /// </list>
    ///
    /// <para>找不到任何合法候选 ⇒ <c>null</c>（调用方照旧走「本工序排不下」的既有分支）。</para>
    /// </summary>
    private (int ResourceId, int Rank)? SelectAdapterResourceCandidate(
        LogicalProductionDemand demand,
        OperationNode operation,
        List<int> eligibleResources,
        DateTime earliestStart,
        ConstraintContext constraints,
        IReadOnlyList<FinalTaskDraft> k07Tasks,
        List<FinalTaskDraft> tasks,
        HashSet<(int ResourceId, DateTime Start)>? avoidPlacements)
    {
        var entries = BuildOccupancyEntries(k07Tasks.Concat(tasks).ToList(), constraints);
        var dueBound = constraints.EffectiveDueJudgementBound(demand);

        var eligibilityKey = new EligibilityLookupKey(
            demand.MaterialId, operation.ProductionDepartmentId, operation.RouteCode,
            operation.PathId, operation.OperationCode);
        constraints.OperationResourcePriorities.TryGetValue(eligibilityKey, out var resourcePriorities);
        int TierOf(int id)
            => resourcePriorities is not null && resourcePriorities.TryGetValue(id, out var p)
                ? p
                : int.MaxValue;

        // 显式偏好/锚点：与 P2 同一口径（含 Continuation 的身份收窄）。
        var preferenceApplies = !demand.IsContinuation
            || (string.Equals(operation.OperationCode, demand.StartOperationCode, StringComparison.Ordinal)
                && (string.IsNullOrEmpty(demand.StartStageCode)
                    || string.Equals(operation.StageCode, demand.StartStageCode, StringComparison.Ordinal)));

        int? preferred = null;
        if (preferenceApplies)
        {
            if (!string.IsNullOrEmpty(demand.PreferredResourceCode)
                && constraints.ResourceIdsByCode.TryGetValue(demand.PreferredResourceCode!, out var byCode))
            {
                preferred = byCode;
            }
            preferred ??= demand.PreferredResourceId;
        }

        var anchorCounts = constraints.BottleneckAnchorResourceId is int anchorId
            && (constraints.BottleneckMode == DynamicBottleneckMode.ForceAnchor
                || (constraints.BottleneckMode == DynamicBottleneckMode.PreferAnchor
                    && constraints.ResourcesWithStaticLoad.Contains(anchorId)));

        bool IsExplicit(int id)
            => (preferenceApplies && (id == preferred || id == demand.FallbackResourceId))
               || (anchorCounts && id == constraints.BottleneckAnchorResourceId);

        var candidates = new List<(DateTime End, bool OnTime, bool Explicit, int Tier)>();
        var candidateResourceIds = new List<int>();
        var candidateRanks = new List<int>();

        for (var ri = 0; ri < eligibleResources.Count; ri++)
        {
            var resourceId = eligibleResources[ri];

            var capacityFactor = GetCapacityFactor(demand.MaterialId, operation, resourceId, constraints);
            if (capacityFactor is null || capacityFactor <= 0) continue;

            var adjustedDuration = operation.StandardDuration * demand.PlannedProcessQty / capacityFactor.Value;
            var processDuration = TimeSpan.FromMinutes((double)adjustedDuration);

            var resourceEntries = entries.TryGetValue(resourceId, out var re)
                ? re
                : new List<SlotOccupancyEntry>();

            var found = SetupOptimizer.FindSlotWithAdapter(
                earliestStart, processDuration, resourceId,
                operation.OperationCode, operation.ProductionDepartmentId, operation.StageCode,
                demand.MaterialId, constraints, resourceEntries);

            if (!found.HasValue) continue;

            if (avoidPlacements is not null
                && avoidPlacements.Contains((resourceId, found.Value.Slot.Start)))
            {
                continue;
            }

            var end = found.Value.Slot.End;
            var onTime = dueBound == DateTime.MaxValue || end <= dueBound;

            candidates.Add((end, onTime, IsExplicit(resourceId), TierOf(resourceId)));
            candidateResourceIds.Add(resourceId);
            candidateRanks.Add(ri);
        }

        var winner = PickPreferredCandidateIndex(candidates);
        return winner < 0 ? null : (candidateResourceIds[winner], candidateRanks[winner]);
    }

    /// <summary>
    /// **四层择优（纯函数）**：返回胜者下标；空集 ⇒ -1。
    ///
    /// <para>次序（与 P2 既有实现同序，0号位 G3 裁决「按期最优先」）：</para>
    /// <list type="number">
    ///   <item>按期 &gt; 不按期；</item>
    ///   <item>同为按期：显式偏好/锚点 &gt; 普通 → Priority 层（小者优先）→ 完成更早；</item>
    ///   <item>都不按期：完成更早 → 显式偏好/锚点 → Priority 层；</item>
    ///   <item>完全相同 ⇒ 保留原序靠前者（调用方传入的顺序 = 偏好顺序）。</item>
    /// </list>
    ///
    /// <para>抽成纯函数只为可直测（四层次序的正反例不依赖资源占用/日历夹具）。</para>
    /// </summary>
    internal static int PickPreferredCandidateIndex(
        IReadOnlyList<(DateTime End, bool OnTime, bool Explicit, int Tier)> candidates)
    {
        if (candidates.Count == 0) return -1;

        var best = 0;
        for (var i = 1; i < candidates.Count; i++)
        {
            var c = candidates[i];
            var b = candidates[best];

            bool take;
            if (c.OnTime != b.OnTime)
            {
                take = c.OnTime;
            }
            else if (c.OnTime)
            {
                if (c.Explicit != b.Explicit) take = c.Explicit;
                else if (c.Tier != b.Tier) take = c.Tier < b.Tier;
                else take = c.End < b.End;
            }
            else
            {
                if (c.End != b.End) take = c.End < b.End;
                else if (c.Explicit != b.Explicit) take = c.Explicit;
                else take = c.Tier < b.Tier;
            }

            if (take) best = i;
        }

        return best;
    }

    /// <summary>
    /// P0-03 批级修复入口：**先取图，再修**。
    ///
    /// 2026-11-20（本号位）：新增「失败批候选路径重试」—— 取不到图时，若本批 Phase2 已登记过
    /// **它自己试过的候选路径**（`FailedBatchAttemptedRoutePaths`），按**同一候选顺序**逐条重试。
    /// 这不是"重选路径"：候选集合与顺序全部来自 Phase2 的试排记录（RT-002 下本就没有"被选中的路径"）。
    /// 仍全部落空 ⇒ 与旧口径一致：Fail Closed、0 Task（**不猜**）。
    /// </summary>
    private List<FinalTaskDraft> TryResourceSwitch(
        LogicalProductionDemand demand,
        string batchDraftKey,
        ConstraintContext constraints,
        Dictionary<int, List<TimeWindow>> resourceOccupancy,
        SuccessorLookup successorLookup,
        DomainSolveRequest request,
        DateTime dynamicMaterialFloor,
        out bool materialInsufficient,
        RepairRollbackJournal? rollbackJournal = null,
        HashSet<(int ResourceId, DateTime Start)>? avoidPlacements = null,
        K06RepairUnitTransaction? unitTx = null,
        IReadOnlyList<FinalTaskDraft>? k07Tasks = null)
    {
        // 供给不足**不得静默**（0号位 2026-10-26 四份整改单 P0 ③「Phase4／5 供给不足补原因码」）：
        //   缺料时本方法返回空表，旧实现的调用方只看到「没修出 Task」⇒ 分不清是**缺料**、
        //   **无可用时间槽**、还是**无合格资源** —— 三者指向完全相反的方向（采购 / 产能日历 / 工艺主数据）。
        //   由本出参把「缺料」这一条因回传，调用方在需求级去重后登记原因码。
        materialInsufficient = false;

        // **批级**取图（P0-03；RT-002「局部修复不得换路径」）：本批选中路径 → 需求固定路径 → 唯一那条。
        //   多批时各批可能走不同 Path ⇒ 必须按**批键**取，不能按需求键取（否则串批）。
        if (constraints.TryGetBatchRoutingGraph(
                batchDraftKey, demand.MaterialId, demand.RouteCode, demand.PathId, out var routingGraph))
        {
            return TryResourceSwitchOnGraph(
                demand, batchDraftKey, routingGraph, constraints, resourceOccupancy,
                successorLookup, request, dynamicMaterialFloor, out materialInsufficient,
                rollbackJournal, avoidPlacements, unitTx, k07Tasks);
        }

        // ── 2026-11-20 失败批候选路径重试（见方法注释）──
        // RT-002（冻结规则清单 v1.11:127）逐字：「**A/B 固定真实 RouteCode + PathId，局部修复不得换路径**」。
        //   正常情形下 A/B 的 `demand.RouteCode/PathId` 非空 ⇒ 上面第一个 `if` 已命中固定路径、
        //   **到不了这里**。但若这两列为空（装载缺失的脏数据），本分支就会拿候选集换路径 ⇒ **违反 RT-002**。
        //   ⇒ 显式拦下：A/B 续作批**一律不参与候选路径重试**，宁可 0 Task（Fail Closed）也不换路径。
        if (!demand.IsContinuation
            && constraints.TryGetFailedBatchRoutingGraphs(batchDraftKey, demand.MaterialId, out var attemptedGraphs))
        {
            CrossWindowSlotLocator.ActiveProbe?.RecordStep(
                $"P4_FALLBACK_ATTEMPTED_PATHS:n={attemptedGraphs.Count}");
            foreach (var attemptedGraph in attemptedGraphs)
            {
                // 每次尝试一份回滚日志：失败的尝试若已把前几道工序写进占用/时间线，必须撤回，
                // 否则下一条候选路径会看到"幽灵 Task"占着资源（同一资源同一时刻两个 Task 的伪冲突）。
                var rollback = new RepairRollbackJournal();
                var attemptedTasks = TryResourceSwitchOnGraph(
                    demand, batchDraftKey, attemptedGraph, constraints, resourceOccupancy,
                    successorLookup, request, dynamicMaterialFloor, out var attemptedMaterialInsufficient,
                    rollback, unitTx: unitTx, k07Tasks: k07Tasks);

                // 缺料是**路径无关**的业务结论（同一物料的供给总量）⇒ 任一路径判缺料即如实回传。
                if (attemptedMaterialInsufficient) materialInsufficient = true;

                if (attemptedTasks.Count > 0)
                {
                    CrossWindowSlotLocator.ActiveProbe?.RecordStep("P4_FALLBACK_ATTEMPTED_PATHS_LANDED");
                    return attemptedTasks;
                }

                rollback.Rollback(resourceOccupancy, constraints.ProductTimeline);
            }
        }

        // 2026-11-20 探针（纯观测）：批级取图失败 —— 修复根本没开始，更谈不上找槽/跨窗。
        CrossWindowSlotLocator.ActiveProbe?.RecordStep("P4_ROUTING_GRAPH_MISSING");
        return new List<FinalTaskDraft>();
    }

    /// <summary>
    /// 在**指定的**工艺图上跑一次「资源切换 / 有限 Split」修复（原 `TryResourceSwitch` 主体，逐字未动）。
    /// 唯一新增：可选 <paramref name="rollback"/> —— 多次路径重试时，失败的那次要把自己写进占用/时间线的条目撤回，
    /// 否则下一条候选路径会看到根本不存在的占用（同一资源被别人"幽灵 Task"挡住）。
    /// </summary>
    private List<FinalTaskDraft> TryResourceSwitchOnGraph(
        LogicalProductionDemand demand,
        string batchDraftKey,
        RoutingGraph routingGraph,
        ConstraintContext constraints,
        Dictionary<int, List<TimeWindow>> resourceOccupancy,
        SuccessorLookup successorLookup,
        DomainSolveRequest request,
        DateTime dynamicMaterialFloor,
        out bool materialInsufficient,
        RepairRollbackJournal? rollback = null,
        HashSet<(int ResourceId, DateTime Start)>? avoidPlacements = null,
        K06RepairUnitTransaction? unitTx = null,
        IReadOnlyList<FinalTaskDraft>? k07Tasks = null)
    {
        materialInsufficient = false;

        // P0-01修复：复用 Phase2 的 GetOperationsFromStage，
        // 保证 Phase4 与 Phase2 使用同一套 Kahn 拓扑排序 + StartOperationCode/StartStageCode 裁剪逻辑，
        // 修复此前按 OperationCode 字典序（非拓扑序）遍历导致 StartOperationCode 裁剪被绕过的问题。
        var operations = PhaseTwoInitialScheduler.GetOperationsFromStage(
            demand.StartStageCode,
            demand.StartOperationCode,
            routingGraph,
            constraints,
            out var startFailureReason,
            demand.RequiredStageCode);

        if (operations.Count == 0)
        {
            // StartStageCode/StartOperationCode 非法，或 Routing 有环，无法修复
            CrossWindowSlotLocator.ActiveProbe?.RecordStep($"P4_OPERATIONS_EMPTY:{startFailureReason}");
            return new List<FinalTaskDraft>();
        }

        // ── 2026-11-27｜**失败必须撤回本单元已写入的占用/时间线** ──
        //   缺陷：主修复路径（`TryResourceSwitch` 调用时不传 journal）在本单元**后面某道工序失败**时
        //   直接 `return new List<FinalTaskDraft>()`，可前几道工序已经 `AddOccupancyWindowSorted(...)`
        //   与 `ProductTimeline.Place(...)` 写进去了 ⇒ 占用表里留下**没有任何 Task 的幽灵块**。
        //   后果：同一批的跨窗重试、以及后续所有需求，都被这些凭空存在的块挡住。
        //   实测（FRL 整域重放 `999634_191332` 批001）：第 1 次尝试 M101 落 13568 @2026-12-11 11:25，
        //   在 M102 失败；跨窗重试时 M101 被迫挪到 2026-12-14 08:00 —— 正是被自己上次的残留挡住。
        //   口径：调用方传了 journal（失败批候选路径重试）⇒ 撤回由调用方统一做；没传 ⇒ 本方法自己负责。
        var unitRollback = rollback ?? new RepairRollbackJournal();
        var ownsRollback = rollback is null;

        var tasks = new List<FinalTaskDraft>();
        // P0-05修复：传入所需数量，根据累计可用量确定启动时间，并验证总量是否足够
        var earliestStart = GetMaterialEarliestTime(
            demand.AllocationSequence,
            demand.NetOutputQty,
            constraints,
            request.PlanningStart,
            out bool isMaterialSufficient,
            dynamicMaterialFloor);

        // P0-05修复：物料总量不足时，标记为业务Unscheduled（不是技术失败）
        if (!isMaterialSufficient)
        {
            materialInsufficient = true;        // ← 原因回传（调用方据此登记 `PHASE4_MATERIAL_INSUFFICIENT`）
            CrossWindowSlotLocator.ActiveProbe?.RecordStep("P4_MATERIAL_INSUFFICIENT");
            return new List<FinalTaskDraft>(); // 物料总量不足
        }

        // 块4（任务喂任务）：修复路径也必须遵守子件完成时间下界，父件不得早于子件完成。
        if (dynamicMaterialFloor > earliestStart)
        {
            earliestStart = dynamicMaterialFloor;
        }

        // P0-17修复：改为for循环以便访问下一道工序，应用Routing LagTime
        // R08 §二.3：本轮接纳插入后需要重算 Setup 的同资源后继（单元全部落定后才落值，见 ApplySuccessorSetupRewrites）
        var successorSetupRewrites = new List<(FinalTaskDraft Task, decimal SetupMinutes)>();

        // 2026-11-26｜**定向链式探针**（`APS_CHAIN_TRACE_*`，纯观测）：
        //   整批作废时 Task 会被丢掉 ⇒ 现有 Task/Trace 出口都看不到「逐工序落到哪」。
        //   这里把链上每一步（工序起点/每资源成败/落点/断点）按白名单需求写进 TSV。
        //   ⚠ 未配环境变量 ⇒ `chainTrace` 恒 false，下面每一处都只是跳过一次静态 bool 判定。
        var chainTrace = ChainTrace.IsTarget(demand.LogicalDemandKey);
        if (chainTrace)
        {
            ChainTrace.Write(demand.LogicalDemandKey, batchDraftKey, "P4", "-", demand.StartStageCode,
                "UNIT_START", a: ChainTrace.M((double)demand.PlannedProcessQty),
                b: ChainTrace.T(earliestStart),
                note: $"ops={operations.Count};stage={demand.RequiredStageCode ?? "(null)"}");
        }

        // R11（2026-10-29）：`ResourceTopN` 接线 —— 判定证据只留一次（同一修复单元内多道工序可能都超窗）。
        bool resourceTopNExceededReported = false;

        for (int i = 0; i < operations.Count; i++)
        {
            var operation = operations[i];

            // 获取合格资源列表（P1-01：统一走 Phase2 纯函数 —— 在此前 Phase4 自带旧版**只认 Id、完全不看
            // PreferredResourceCode**，导致 Phase4 局部修复会静默丢弃 Code 软偏好；现与 Phase2 同源。）
            var eligibleResources = PhaseTwoInitialScheduler.OrderResourcesByPreference(
                demand,
                GetEligibleResources(demand.MaterialId, operation, constraints),
                constraints,
                operation.OperationCode,
                operation.StageCode);   // P1-02：软偏好仅作用于当前承接工序（身份 = StageCode + OperationCode）

            // 2026-11-20 探针（纯观测）：先 `is { }` 判空再拼串，探针未开时**零分配**（本方法是热点）。
            if (CrossWindowSlotLocator.ActiveProbe is { } probeForOp)
            {
                probeForOp.RecordStep($"P4_OP:{operation.StageCode}/{operation.OperationCode}:eligible={eligibleResources.Count}");
            }

            if (chainTrace)
            {
                ChainTrace.Write(demand.LogicalDemandKey, batchDraftKey, "P4",
                    operation.OperationCode, operation.StageCode, "OP_START",
                    a: eligibleResources.Count.ToString(),
                    b: ChainTrace.T(earliestStart),
                    note: $"dur={ChainTrace.M((double)operation.StandardDuration * (double)demand.PlannedProcessQty)}min(qty={ChainTrace.M((double)demand.PlannedProcessQty)})");
            }

            FinalTaskDraft? scheduledTask = null;

            // 遍历合格资源，找第一个可用的
            // R11（2026-10-29）：`ResourceTopN` 接线 —— **软优先窗口，不是硬截断**。
            //   先按偏好顺序试前 TopN 个；前 TopN 全试不通时**继续试其余**（绝不把需求拖成未排，
            //   撞 0号位「排不下红线」），只在「靠 TopN 之外的资源才落下」时留一条 Warning，
            //   作为「TopN 配小了」的判别证据。TopN ≤ 0 视为未配置 ⇒ 不设窗口、不留痕。
            int resourceTopN = request.StrategySnapshot.CandidateGuardrail.ResourceTopN;

            // ── 0号位 v2.16 §K07：非 Off ⇒「既有合法候选**跨资源比较**」──
            //   现状（Off）是**首个可容纳即胜出**；受控启用时，先只读地把多台合格资源的合法候选
            //   按**既有四层口径**比较出胜者（按期 → 显式偏好/锚点 → Priority 层 → 完成更早；
            //   同刻保留偏好序靠前者），再让下面的提交循环**只对胜者落地**。
            //   ⚠ 提交块（占用/时间线/后继 Setup 重算/回滚登记）逐字未动 ⇒ 失败撤回语义不变。
            //   ⚠ 不改 Off 行为：Off 时 `adapterWinner` 恒 null，循环与改前逐字相同。
            (int ResourceId, int Rank)? adapterWinner = null;
            if (constraints.K07AdapterMode != K07AdapterMode.Off && k07Tasks is not null)
            {
                adapterWinner = SelectAdapterResourceCandidate(
                    demand, operation, eligibleResources, earliestStart,
                    constraints, k07Tasks, tasks, avoidPlacements);
            }

            for (int ri = 0; ri < eligibleResources.Count; ri++)
            {
                var resourceId = eligibleResources[ri];
                bool beyondResourceTopN = resourceTopN > 0 && ri >= resourceTopN;

                // K07 非 Off：比较已在预选里完成 ⇒ 只对胜者落地（其余资源不再重复找槽）。
                if (adapterWinner is { } adapterWin && resourceId != adapterWin.ResourceId)
                {
                    continue;
                }


                // P0-04修复：Duration = StandardDuration × PlannedProcessQty ÷ CapacityFactor
                // 第4轮Setup修复：加上SetupTime占用资源时间轴
                // 第5轮修复：CapacityFactor缺失或非法时跳过该资源
                var capacityFactor = GetCapacityFactor(demand.MaterialId, operation, resourceId, constraints);
                if (capacityFactor == null || capacityFactor <= 0)
                {
                    if (CrossWindowSlotLocator.ActiveProbe is { } probeNoCap)
                    {
                        probeNoCap.RecordStep($"P4_RES_NO_CAPACITY_FACTOR:{operation.StageCode}/{operation.OperationCode}");
                    }
                    if (chainTrace)
                    {
                        ChainTrace.Write(demand.LogicalDemandKey, batchDraftKey, "P4",
                            operation.OperationCode, operation.StageCode, "RES_NO_CAPACITY",
                            resource: resourceId.ToString(), a: $"rank={ri + 1}");
                    }
                    continue; // CapacityFactor缺失/非法，跳过该资源
                }
                var adjustedDuration = operation.StandardDuration * demand.PlannedProcessQty / capacityFactor.Value;
                var processDuration = TimeSpan.FromMinutes((double)adjustedDuration);

                // item1 接线（阶段二）：Setup = 规则查找「当前工序+当前设备+前产品→当前产品」（v1.2 §2/§5），
                // 不再读 RoutingOperation.SetupTime（§1.2/§20.3 废止）；§12 候选评价即含 Setup。
                // ── 0号位 v2.16 §K07：非 Off ⇒ 改用统一原语一次性找槽（两侧 Setup 逐候选、带产品身份）──
                (TimeWindow Slot, decimal SetupMinutes, SetupOptimizer.SetupResolution Resolution)? found;
                if (constraints.K07AdapterMode != K07AdapterMode.Off && k07Tasks is not null)
                {
                    var entries = BuildOccupancyEntries(k07Tasks.Concat(tasks).ToList(), constraints);
                    var resourceEntries = entries.TryGetValue(resourceId, out var re)
                        ? re
                        : new List<SlotOccupancyEntry>();

                    found = SetupOptimizer.FindSlotWithAdapter(
                        earliestStart, processDuration, resourceId,
                        operation.OperationCode, operation.ProductionDepartmentId, operation.StageCode,
                        demand.MaterialId, constraints, resourceEntries);
                }
                else
                {
                    found = SetupOptimizer.FindSlotWithDynamicSetup(
                        earliestStart, processDuration, resourceId,
                        operation.OperationCode, operation.ProductionDepartmentId, operation.StageCode, demand.MaterialId,
                        constraints.ProductTimeline, constraints.SetupExactRules, constraints.SetupDefaultRules,
                        // R08 §二.3：候选槽先过「插入后邻接校验」—— 会顶到同资源后继的槽直接不合法（不再事后补救）
                        (f, total) => FindSlotAvoidingSuccessorSetup(
                            f, total, resourceId, demand.MaterialId, constraints, resourceOccupancy, successorLookup, request.PlanningEnd));
                }

                // ── 2026-11-27（0号位 v1.7 §C）：失败重试不得总选同一劣质位置 ──
                //   上一次尝试在本资源落下的占用起点若已被列为「已否决」，就当没找到槽 ⇒
                //   继续试下一台资源 / 下一个窗口（候选变更）。否则「撤回 → 重试」会原样落回同一处，
                //   r14493 的退化正是这个形态（M102 每次都抢 13563 的 2027-09-23 24:xx 空位）。
                if (found.HasValue && avoidPlacements is not null
                    && avoidPlacements.Contains((resourceId, found.Value.Slot.Start)))
                {
                    found = null;
                    if (chainTrace)
                    {
                        ChainTrace.Write(demand.LogicalDemandKey, batchDraftKey, "P4",
                            operation.OperationCode, operation.StageCode, "RES_NO_SLOT",
                            resource: resourceId.ToString(), a: $"rank={ri + 1}",
                            note: "avoidedPreviousAttempt");
                    }
                }

                if (!found.HasValue && CrossWindowSlotLocator.ActiveProbe is { } probeMiss)
                {
                    // 2026-11-20 探针：本次「工序×资源」在**单窗 + （若已放行）跨窗**下都没找到槽。
                    probeMiss.RecordStep($"P4_RES_NO_SLOT:{operation.StageCode}/{operation.OperationCode}");
                }
                if (chainTrace && !found.HasValue)
                {
                    ChainTrace.Write(demand.LogicalDemandKey, batchDraftKey, "P4",
                        operation.OperationCode, operation.StageCode, "RES_NO_SLOT",
                        resource: resourceId.ToString(), a: $"rank={ri + 1}",
                        b: $"need={ChainTrace.M((double)adjustedDuration)}min");
                }

                if (found.HasValue)
                {
                    var (occSlot, setupMinutes, setupResolution) = found.Value;
                    if (chainTrace)
                    {
                        ChainTrace.Write(demand.LogicalDemandKey, batchDraftKey, "P4",
                            operation.OperationCode, operation.StageCode, "RES_LAND",
                            resource: resourceId.ToString(),
                            a: ChainTrace.T(occSlot.Start), b: ChainTrace.T(occSlot.End),
                            note: $"rank={ri + 1};need={ChainTrace.M((double)adjustedDuration)}min"
                                  + $";span={ChainTrace.M((occSlot.End - occSlot.Start).TotalMinutes)}min"
                                  + $";setup={ChainTrace.M((double)setupMinutes)}min");
                    }
                    // Task的PlannedStartTime是加工开始时间（Setup之后）
                    var taskStart = occSlot.Start + TimeSpan.FromMinutes((double)setupMinutes);
                    // SetupSource 填充：解析命中类型 → 大写 5 值（5号位 值契约统一 20260921）
                    var taskSetupSource = SetupOptimizer.SetupOutcomeToSource(setupResolution.Outcome);
                    scheduledTask = CreateTask(demand, operation, resourceId, taskStart, occSlot.End, adjustedDuration, setupMinutes, constraints, batchDraftKey, taskSetupSource);

                    // 临时占用：从Setup开始（2026-11-16：改走有序写入，零时长窗不入表）
                    AddOccupancyWindowSorted(resourceOccupancy, resourceId, occSlot);
                    constraints.ProductTimeline.Place(resourceId, occSlot.End, demand.MaterialId);
                    // 2026-11-20：多路径重试时，失败尝试必须撤回自己写下的占用/时间线（见 RepairRollbackJournal）。
                    unitRollback.AddedOccupancy(resourceId, occSlot);
                    unitRollback.Placed(resourceId, occSlot.End, demand.MaterialId);

                    // R11：靠 TopN 之外的资源才落下 ⇒ 记「TopN 配小了」的证据（不阻断、不回滚）。
                    if (beyondResourceTopN && !resourceTopNExceededReported)
                    {
                        resourceTopNExceededReported = true;
                        constraints.TraceNotes.Add(new SolveTraceNote
                        {
                            Key = demand.LogicalDemandKey ?? batchDraftKey,
                            ReasonCode = "PHASE4_RESOURCE_TOPN_EXCEEDED",
                            Message = $"需求 `{demand.LogicalDemandKey}`（批 `{batchDraftKey}`，物料 {demand.MaterialId}）"
                                      + $"工序 `{operation.StageCode}/{operation.OperationCode}` 的合格资源共 "
                                      + $"{eligibleResources.Count} 个，前 `ResourceTopN={resourceTopN}` 个均无可用槽，"
                                      + $"最后由第 {ri + 1} 个（资源 {resourceId}）落下 ⇒ **未丢任务**，"
                                      + "但 TopN 窗口偏小。`ResourceTopN` 按软优先窗口消费（硬截断会造出未排，撞排不下红线）。",
                            Level = "Warning"
                        });
                    }

                    // R08 §二.3：接纳本槽后，同资源紧邻后继的「前产品」变成本需求 ⇒ 它的 Setup 要重算。
                    //   ① 判定阶段（FindSlotAvoidingSuccessorSetup）已保证**变大也不会顶到我**；
                    //   ② 这里登记「落值」意图，单元全部落定后再改（单元失败 ⇒ 邻居旧值原样保留）；
                    //   ③ Setup **变大**时立刻把扩出来的那段记进占用图（保守方向）：同一单元后续工序
                    //      若还落在本资源上，不得把邻居的新 Setup 段当成空档。
                    var (succBlockUntil, succTask, succSetup) =
                        EvaluateSuccessorSetup(resourceId, occSlot, demand.MaterialId, constraints, successorLookup);
                    if (succBlockUntil is null && succTask is not null && succSetup != succTask.SetupTime)
                    {
                        successorSetupRewrites.Add((succTask, succSetup));

                        if (succSetup > succTask.SetupTime)
                        {
                            var newSuccOccStart = succTask.PlannedStartTime.AddMinutes(-(double)succSetup);
                            var succWindows = resourceOccupancy[resourceId];
                            for (var w = 0; w < succWindows.Count; w++)
                            {
                                var window = succWindows[w];
                                if (window.End != succTask.PlannedEndTime) continue;
                                if (window.Start <= newSuccOccStart) break;   // 已经是更早的起点，无需再扩

                                succWindows[w] = new TimeWindow(newSuccOccStart, window.End);
                                break;
                            }
                        }
                    }

                    // P0-17修复：应用Routing LagTime到下道工序的最早开始时间
                    earliestStart = occSlot.End;
                    if (i < operations.Count - 1)
                    {
                        var nextOperation = operations[i + 1];
                        var lagTime = GetLagTime(
                            OperationNodeKey.Of(operation.StageCode, operation.OperationCode),
                            OperationNodeKey.Of(nextOperation.StageCode, nextOperation.OperationCode),
                            routingGraph);
                        earliestStart = earliestStart.AddMinutes((double)lagTime);
                    }
                    break;
                }
            }

            if (scheduledTask == null)
            {
                // 第4轮Split修复：当前工序无法在任何资源找到完整时间槽时，尝试有限Split
                // P0-07：连续份额不可被普通 Split 破坏逐工单身份，禁止拆分。
                // NoSplitMerge（不拆不合）显式落实（0号位 2026-10-07 裁决 `:246`／职责表 `:357`）：
                //   与 Phase2 合批守卫同一口径，显式读该冻结字段，不再只靠 IsContinuation 间接覆盖。
                if (request.StrategySnapshot.Parameters.AllowSplit && !demand.IsContinuation
                    && !demand.NoSplitMerge && demand.PlannedProcessQty > 1.0m)
                {
                    var splitTasks = TrySplitOperation(
                        demand,
                        operation,
                        batchDraftKey,
                        eligibleResources,
                        earliestStart,
                        constraints,
                        resourceOccupancy,
                        request.PlanningEnd,
                        request.StrategySnapshot.Parameters.SplitAlternatives,
                        request.StrategySnapshot.Parameters.MinBatchQty);

                    if (splitTasks.Count > 0)
                    {
                        // Split成功：更新资源占用，推进下道工序最早开始时间
                        // 第5轮修复：Split Task的资源占用必须包含Setup时间
                        foreach (var splitTask in splitTasks)
                        {
                            // 非资源 Task（ResourceId=NULL）不占资源，跳过登记
                            if (splitTask.ResourceId is not int ridSplit) continue;
                            if (!resourceOccupancy.ContainsKey(ridSplit))
                            {
                                resourceOccupancy[ridSplit] = new List<TimeWindow>();
                            }
                            // PlannedStartTime是Setup后的加工开始时间，资源占用要从Setup开始算
                            var setupDuration = TimeSpan.FromMinutes((double)splitTask.SetupTime);
                            var resourceStart = splitTask.PlannedStartTime - setupDuration;
                            var splitWindow = new TimeWindow(resourceStart, splitTask.PlannedEndTime);
                            // ── 2026-12-04（0号位 v2.14 §2 Q3）：**统一有序插入** ──
                            //   旧写法 `List.Add` 是尾插；拆出多件时若中间件先落、后续件更早，
                            //   占用表会脱离「按 Start 升序」不变式（本文件 `AddOccupancyWindowSorted`
                            //   与 Phase2 `AddOccupancyWindow` 的二分插入都以该不变式为前提）。
                            //   读侧 `FindForwardSlot` / `CrossWindowSlotLocator` 各有自检重排兜底，
                            //   故此前不是可复现缺陷；此处改为**写侧守恒**，不再依赖读侧补救。
                            AddOccupancyWindowSorted(resourceOccupancy, ridSplit, splitWindow);
                            // item1 接线（阶段二）：拆分件逐个登记产品时间线（首件前产品=时间线邻接，后续件=前件同产品）
                            constraints.ProductTimeline.Place(ridSplit, splitTask.PlannedEndTime, splitTask.MaterialId);
                            unitRollback.AddedOccupancy(ridSplit, splitWindow);
                            unitRollback.Placed(ridSplit, splitTask.PlannedEndTime, splitTask.MaterialId);
                        }

                        tasks.AddRange(splitTasks);

                        if (chainTrace)
                        {
                            ChainTrace.Write(demand.LogicalDemandKey, batchDraftKey, "P4",
                                operation.OperationCode, operation.StageCode, "OP_SPLIT",
                                a: $"n={splitTasks.Count}",
                                b: ChainTrace.T(splitTasks.Max(t => t.PlannedEndTime)));
                        }

                        // 更新earliestStart为所有Split Task的最晚结束时间
                        earliestStart = splitTasks.Max(t => t.PlannedEndTime);
                        if (i < operations.Count - 1)
                        {
                            var nextOperation = operations[i + 1];
                            var lagTime = GetLagTime(
                            OperationNodeKey.Of(operation.StageCode, operation.OperationCode),
                            OperationNodeKey.Of(nextOperation.StageCode, nextOperation.OperationCode),
                            routingGraph);
                            earliestStart = earliestStart.AddMinutes((double)lagTime);
                        }
                        continue; // Split成功，继续下一道工序
                    }
                }

                // Split失败或不允许Split：修复失败
                if (CrossWindowSlotLocator.ActiveProbe is { } probeOpFail)
                {
                    probeOpFail.RecordStep($"P4_OP_UNRESOLVED:{operation.StageCode}/{operation.OperationCode}");
                }
                if (chainTrace)
                {
                    ChainTrace.Write(demand.LogicalDemandKey, batchDraftKey, "P4",
                        operation.OperationCode, operation.StageCode, "OP_FAIL",
                        a: $"eligible={eligibleResources.Count}",
                        b: ChainTrace.T(earliestStart),
                        note: $"splitAllowed={request.StrategySnapshot.Parameters.AllowSplit}"
                              + $";noSplitMerge={demand.NoSplitMerge}"
                              + $";isCont={demand.IsContinuation}");
                    ChainTrace.Write(demand.LogicalDemandKey, batchDraftKey, "P4", "-", "-",
                        "UNIT_FAIL", a: $"tasksBefore={tasks.Count}");
                }

                // 单元失败 ⇒ **撤回本单元已写入的占用/时间线**（见方法开头注释）。
                //   调用方传了 journal（失败批候选路径重试）时，撤回由调用方统一做，这里不重复。
                if (ownsRollback)
                {
                    unitRollback.Rollback(resourceOccupancy, constraints.ProductTimeline);
                }

                return new List<FinalTaskDraft>();
            }

            tasks.Add(scheduledTask);
        }

        // R08 §二.3：整只修复单元落定后才给邻居落值（单元失败 ⇒ 邻居旧对象原样保留）
        // 2026-12-04（v2.14 §2 Q3）：改写同时登记到事务，供提交前失败时精确恢复。
        if (!ApplySuccessorSetupRewrites(successorSetupRewrites, successorLookup, resourceOccupancy, unitTx))
        {
            // 2026-12-12（0号位 v1.9 I-3-2）：后继改写找不到/歧义 ⇒ 本单元安全失败、整体回滚。
            //   ⚠ 必须经 unitTx 回滚：它同时撤销 journal（占用/时间线）**和**已登记的后继改写；
            //   只撤 journal 会留下已改写但未登记回滚的后继窗（实测导致后续匹配错乱）。
            if (unitTx is not null)
            {
                unitTx.Rollback(resourceOccupancy, constraints.ProductTimeline, successorLookup.Tasks);
            }
            else if (ownsRollback)
            {
                unitRollback.Rollback(resourceOccupancy, constraints.ProductTimeline);
            }

            return new List<FinalTaskDraft>();
        }

        if (CrossWindowSlotLocator.ActiveProbe is { } probeOk)
        {
            probeOk.RecordStep($"P4_UNIT_LANDED:tasks={tasks.Count}");
        }
        if (chainTrace)
        {
            ChainTrace.Write(demand.LogicalDemandKey, batchDraftKey, "P4", "-", "-",
                "UNIT_OK", a: $"tasks={tasks.Count}",
                b: ChainTrace.T(tasks.Count > 0 ? tasks.Max(t => t.PlannedEndTime) : DateTime.MinValue));
        }
        return tasks;
    }

    /// <summary>
    /// P0-08：从已排 Task 反推各 PI 连续份额的完成时间，供修复路径的自由份额做「不得早于连续份额」的时间下界。
    /// </summary>
    private static Dictionary<string, DateTime> BuildContinuityCompletionByPI(
        IReadOnlyList<LogicalProductionDemand> demands,
        List<FinalTaskDraft> scheduledTasks)
    {
        var map = new Dictionary<string, DateTime>();
        var demandByKey = demands.ToDictionary(d => d.LogicalDemandKey);
        foreach (var task in scheduledTasks)
        {
            if (demandByKey.TryGetValue(task.SourceDraftId, out var demand)
                && demand.IsContinuation
                && !string.IsNullOrEmpty(demand.ProductionInstructionNo))
            {
                var pi = demand.ProductionInstructionNo!;
                if (!map.TryGetValue(pi, out var existing) || task.PlannedEndTime > existing)
                    map[pi] = task.PlannedEndTime;
            }
        }
        return map;
    }

    /// <summary>
    /// 块4（任务喂任务）：计算某需求的「子件完成时间」动态物料下界。
    /// 与 Phase2.GetDynamicMaterialFloor 口径一致：取所有直接子件已排完成时间的最大值。
    /// 任一子件未成功排程（缺料）时 childUnavailable=true，调用方应保持该需求 Unscheduled。
    /// P1-05：internal static 供 Phase5 Gap Compaction 复用。
    /// </summary>
    /// <summary>
    /// 2026-12-04（K06-3）：TaskId → 该 Task 的真实份额（ATS）。空表表示本 Run 无份额证据。
    /// </summary>
    private static Dictionary<string, List<AllocationTaskShare>> BuildK06ShareIndex(
        InitialScheduleResult scheduleResult,
        DomainSolveRequest request)
    {
        var shares = FiniteCapacitySolver.BuildK06Shares(scheduleResult, request);
        if (shares.Count == 0) return new Dictionary<string, List<AllocationTaskShare>>(StringComparer.Ordinal);

        var map = new Dictionary<string, List<AllocationTaskShare>>(StringComparer.Ordinal);
        foreach (var share in shares)
        {
            if (string.IsNullOrEmpty(share.FinalDraftId)) continue;
            if (!map.TryGetValue(share.FinalDraftId, out var list))
            {
                map[share.FinalDraftId] = list = new List<AllocationTaskShare>();
            }
            list.Add(share);
        }
        return map;
    }

    /// <summary>
    /// **K06-3 必要数量阈值下界**（0号位 v2.14 §3）：
    /// 父件下界 = max(既有时间下界, max_e(τ_e + lag_e))。
    ///
    /// <para>只在「真实边 + 真实份额」都可用时抬高下界；缺边、同父同子多边、无份额证据、
    /// 累计不足 ⇒ **回落原下界**并留一条 `K06_REQUIRED_QTY_FALLBACK`，不猜、不用近似冒充。</para>
    /// </summary>
    internal static PhaseTwoInitialScheduler.SharedSupplyFloorStatus TryApplyRequiredQuantityFloor(
        DomainSolveRequest request,
        InitialScheduleResult scheduleResult,
        List<FinalTaskDraft> repairedSoFar,
        string demandKey,
        ConstraintContext constraints,
        Dictionary<string, decimal> pendingReservations,
        HashSet<string> fallbackReported,
        ref DateTime floor,
        decimal attemptQty = 0m)
        => TryApplyRequiredQuantityFloorCore(
            request, scheduleResult, repairedSoFar, demandKey, constraints,
            pendingReservations, fallbackReported, ref floor, out _, attemptQty);

    /// <summary>
    /// 同上，并带出**检查时选中的逐来源份额**（0号位 v2.23 §2.1）。
    /// </summary>
    internal static PhaseTwoInitialScheduler.SharedSupplyFloorStatus TryApplyRequiredQuantityFloor(
        DomainSolveRequest request,
        InitialScheduleResult scheduleResult,
        List<FinalTaskDraft> repairedSoFar,
        string demandKey,
        ConstraintContext constraints,
        Dictionary<string, decimal> pendingReservations,
        HashSet<string> fallbackReported,
        ref DateTime floor,
        out Dictionary<(string ChildKey, string SourceId), decimal> reservationDetails,
        decimal attemptQty = 0m)
        => TryApplyRequiredQuantityFloorCore(
            request, scheduleResult, repairedSoFar, demandKey, constraints,
            pendingReservations, fallbackReported, ref floor, out reservationDetails, attemptQty);

    private static PhaseTwoInitialScheduler.SharedSupplyFloorStatus TryApplyRequiredQuantityFloorCore(
        DomainSolveRequest request,
        InitialScheduleResult scheduleResult,
        List<FinalTaskDraft> repairedSoFar,
        string demandKey,
        ConstraintContext constraints,
        Dictionary<string, decimal> pendingReservations,
        HashSet<string> fallbackReported,
        ref DateTime floor,
        out Dictionary<(string ChildKey, string SourceId), decimal> reservationDetails,
        decimal attemptQty = 0m)
    {
        reservationDetails = new Dictionary<(string ChildKey, string SourceId), decimal>();
        var edges = new List<(string ChildKey, decimal RequiredQty, decimal LagMinutes)>();
        foreach (var kv in constraints.CrossMaterialEdges)
        {
            if (!string.Equals(kv.Key.Parent, demandKey, StringComparison.Ordinal)) continue;

            if (constraints.CrossMaterialEdgeAmbiguous.Contains(kv.Key) || kv.Value.Count != 1)
            {
                ReportRequiredQuantityFallback(constraints, demandKey, fallbackReported,
                    $"K06_EDGE_MULTI_UNRESOLVED({kv.Key.Child})");
                return PhaseTwoInitialScheduler.SharedSupplyFloorStatus.OrderUnresolved;
            }

            var edge = kv.Value[0];
            if (edge.RequiredQty <= 0m) continue;
            edges.Add((edge.ChildKey, edge.RequiredQty, edge.LagMinutes));
        }
        if (edges.Count == 0) return PhaseTwoInitialScheduler.SharedSupplyFloorStatus.Ok;

        var combinedTasks = scheduleResult.ScheduledTasks.Concat(repairedSoFar).ToList();

        // 前缀按**父件业务顺序**（DemandSequence），不按「谁先落定」——否则后序父件先落定
        // 就成了事实上的业务优先级（0号位 v2.16/v2.17「逐父顺序不得新造业务优先级」）。
        var businessPrefixes = SharedSupplyLedger.TryComputeBusinessPrefixes(
            request, constraints, demandKey, edges.Select(e => e.ChildKey).ToArray());

        // 0号位 v2.20 §3.1：本父件在各子件上的已提交量（总量守恒闸；时间前缀仍按业务顺序）。
        var ownCommittedByChild = edges.ToDictionary(
            e => e.ChildKey,
            e => constraints.SharedSupplyCommittedByEdge.TryGetValue((demandKey, e.ChildKey), out var committed) ? committed : 0m,
            StringComparer.Ordinal);

        // 0号位 v2.21 §3.1-3：逐单元按**实际候选批**折算本次必要量（父批净量占需求净量的比例，
        //   线性 BOM 口径），而不是把全边剩余量一概当作本次批需求；`attemptQty=0` 保持原全量口径（P2）。
        Dictionary<string, decimal>? requestedQtyByChild = null;
        if (attemptQty > 0m)
        {
            var parentNet = request.LogicalProductionDemands
                .FirstOrDefault(d => string.Equals(d?.LogicalDemandKey, demandKey, StringComparison.Ordinal))?.NetOutputQty ?? 0m;
            requestedQtyByChild = new Dictionary<string, decimal>(StringComparer.Ordinal);
            foreach (var e in edges)
            {
                var own = ownCommittedByChild.TryGetValue(e.ChildKey, out var ownQty) ? ownQty : 0m;
                var remaining = Math.Max(0m, e.RequiredQty - own);
                var need = parentNet > 0m
                    ? e.RequiredQty * attemptQty / parentNet
                    : Math.Min(remaining, attemptQty);
                requestedQtyByChild[e.ChildKey] = Math.Min(remaining, Math.Max(0m, need));
            }
        }

        if (!SharedSupplyLedger.TryComputeEdgeFloors(
                edges,
                // 0号位 v2.28 §一（甲）：P4 与 P2/P5 同一判据（必要 Stage 无工序 ⇒ 前段产出 + 适用 LT）。
                child => SharedSupplyLedger.BuildTimelineForDemand(request, combinedTasks, child, constraints),
                constraints.SharedSupplyConsumedQty,
                out var quantityFloor,
                out var localReservations,
                out var failures,
                out var reservationSlices,
                businessPrefixByChild: businessPrefixes,
                ownCommittedByChild: ownCommittedByChild,
                requestedQtyByChild: requestedQtyByChild,
                supplyFactKindForChild: child => SharedSupplyLedger.ClassifySupplyFacts(
                    request, combinedTasks, child, constraints),
                committedBySource: constraints.SharedSupplyConsumedBySource))
        {
            // 数量/供给不足 ⇒ 局部未闭合，不得回落全量完工把父件修下去。
            var unreached = failures.Any(f => f.Contains("K06_SHARED_SUPPLY_UNREACHED", StringComparison.Ordinal));
            if (unreached)
            {
                constraints.TraceNotes.Add(new SolveTraceNote
                {
                    Key = demandKey,
                    ReasonCode = "K06_SHARED_SUPPLY_UNREACHED",
                    Level = "Info",
                    Message = "共享供给按业务顺序累计不足，局部未闭合（P4 不修复）：" + string.Join("；", failures)
                });
                return PhaseTwoInitialScheduler.SharedSupplyFloorStatus.SupplyUnreached;
            }

            ReportRequiredQuantityFallback(constraints, demandKey, fallbackReported, string.Join("；", failures));
            return PhaseTwoInitialScheduler.SharedSupplyFloorStatus.OrderUnresolved;
        }

        // 全部直接子件都被台账覆盖 ⇒ **替换**下界（可提前也可推后）；部分覆盖 ⇒ 取 max。
        var covered = new HashSet<string>(edges.Select(e => e.ChildKey), StringComparer.Ordinal);
        var allChildrenCovered = constraints.CrossMaterialParentToChildren.TryGetValue(demandKey, out var allChildren)
                                 && allChildren.All(c => covered.Contains(c));
        floor = allChildrenCovered
            ? quantityFloor
            : (quantityFloor > floor ? quantityFloor : floor);

        // 预留**只登记、不立即生效**；调用方在真实落定后推进 `SharedSupplyConsumedQty`。
        foreach (var reservation in localReservations)
        {
            pendingReservations[reservation.Key] =
                (pendingReservations.TryGetValue(reservation.Key, out var existing) ? existing : 0m)
                + reservation.Value;
        }

        // 0号位 v2.23 §2.1：带出本次选中的逐来源份额，提交点照此提交，不再按 FIFO 重推。
        foreach (var slice in reservationSlices)
        {
            var key = (slice.ChildKey, slice.SourceId);
            reservationDetails[key] = reservationDetails.GetValueOrDefault(key) + slice.Qty;
        }

        return PhaseTwoInitialScheduler.SharedSupplyFloorStatus.Ok;
    }

    /// <summary>
    /// 0号位 v2.21 §3.1-3：**逐单元**提交共享供给预留（成功才提交、失败整体不提交）。
    /// 按实际供给来源逐条归属（`LINEAGE:{seq}` / `TASK:{批键}`），只提交本单元实际需要的量，
    /// 不再在需求级把「全边剩余量」一次性计入（否则部分落定会虚占整边份额）。
    /// </summary>
    /// <summary>
    /// 测试钩子：与生产**同一份实现**（不另写公式），用于钉住
    /// 「明细缺失 / 合计不符 ⇒ 四账一笔都不写」这条 0号位 v2.24 §2.1-2 的硬要求。
    /// </summary>
    internal static bool CommitSharedSupplyReservationsForTest(
        DomainSolveRequest request,
        InitialScheduleResult scheduleResult,
        List<FinalTaskDraft> repairedSoFar,
        ConstraintContext constraints,
        string demandKey,
        IReadOnlyDictionary<string, decimal> reservations,
        IReadOnlyDictionary<(string ChildKey, string SourceId), decimal>? reservationDetails,
        out string failure)
        => CommitSharedSupplyReservations(
            request, scheduleResult, repairedSoFar, constraints, demandKey, reservations, reservationDetails, out failure);

    private static bool CommitSharedSupplyReservations(
        DomainSolveRequest request,
        InitialScheduleResult scheduleResult,
        List<FinalTaskDraft> repairedSoFar,
        ConstraintContext constraints,
        string demandKey,
        IReadOnlyDictionary<string, decimal> reservations,
        IReadOnlyDictionary<(string ChildKey, string SourceId), decimal>? reservationDetails,
        out string failure)
    {
        failure = string.Empty;
        if (reservations.Count == 0) return true;

        // ── 0号位 v2.29 §2.3：**先核完整写集，再一次性写** ──
        //   改前：逐子件「缺明细 / 合计不符 ⇒ 留痕后 continue、其余照写」⇒
        //     一个单元里部分子件提交、部分跳过，落下**半本账**；P5 再用它算齐套时点，分叉无从察觉。
        //     而且「拒绝单个台账写入 ≠ 拒绝候选」——调用方已经把 Task 加进去了。
        //   改后：两趟。第①趟只校验不写；任一条不满足 ⇒ 返回 false，**一本账都不动**，
        //     由调用方连 Task/占用/两侧 Setup 一起撤销（整单元拒绝，不是部分提交）。
        var plan = new List<(string ChildKey, List<(string SourceId, decimal Qty)> Slices, decimal Total)>();

        foreach (var reservation in reservations)
        {
            if (reservation.Value <= 0m) continue;

            // ── 0号位 v2.23 §2.1：提交**检查时选中的逐来源份额**，不按 FIFO 重推 ──
            List<(string SourceId, decimal Qty)>? slices = null;
            if (reservationDetails is not null)
            {
                slices = reservationDetails
                    .Where(kv => kv.Value > 0m
                                 && string.Equals(kv.Key.ChildKey, reservation.Key, StringComparison.Ordinal))
                    .Select(kv => (kv.Key.SourceId, kv.Value))
                    .ToList();
                if (slices.Count == 0) slices = null;
            }

            if (slices is null)
            {
                failure = $"缺少逐来源明细（子件 {reservation.Key}，量 {reservation.Value}）";
                return false;
            }

            var sliceSum = slices.Sum(s => s.Qty);
            if (Math.Abs(sliceSum - reservation.Value) > 0.0001m)
            {
                failure = $"预留明细合计 {sliceSum} ≠ 汇总预留 {reservation.Value}（子件 {reservation.Key}）";
                return false;
            }

            plan.Add((reservation.Key, slices, sliceSum));
        }

        // 第②趟：全部校验通过后才动账。
        foreach (var (childKey, slices, total) in plan)
        {
            foreach (var (sourceId, qty) in slices)
            {
                var sourceKey = (childKey, sourceId);
                constraints.SharedSupplyConsumedBySource[sourceKey] =
                    constraints.SharedSupplyConsumedBySource.GetValueOrDefault(sourceKey) + qty;
                // v2.22 §2.1：逐父 + 逐来源账，与上一条同点写入（P5 用它区分「谁占着哪一笔来源」）。
                var parentSourceKey = (demandKey, childKey, sourceId);
                constraints.SharedSupplyCommittedByParentSource[parentSourceKey] =
                    constraints.SharedSupplyCommittedByParentSource.GetValueOrDefault(parentSourceKey) + qty;
            }

            constraints.SharedSupplyConsumedQty[childKey] =
                constraints.SharedSupplyConsumedQty.GetValueOrDefault(childKey) + total;

            // 逐父边提交账（v2.19 §2.2）：只记真实已提交量，供 P2/P4 的业务顺序前缀使用。
            var edgeKey = (demandKey, childKey);
            constraints.SharedSupplyCommittedByEdge[edgeKey] =
                constraints.SharedSupplyCommittedByEdge.GetValueOrDefault(edgeKey) + total;
        }

        return true;
    }

    private static void ReportRequiredQuantityFallback(
        ConstraintContext constraints,
        string demandKey,
        HashSet<string> fallbackReported,
        string detail)
    {
        if (!fallbackReported.Add(demandKey)) return;
        constraints.TraceNotes.Add(new SolveTraceNote
        {
            Key = demandKey,
            ReasonCode = "K06_REQUIRED_QTY_FALLBACK",
            Level = "Info",
            Message = "共享供给台账未能给出下界（回落 max(子件完工)+lag）：" + detail
        });
    }

    internal static DateTime GetDynamicMaterialFloor(
        string demandKey,
        ConstraintContext constraints,
        Dictionary<string, DateTime> demandCompletion,
        out bool childUnavailable,
        List<string>? missingChildren = null,
        IReadOnlyDictionary<string, decimal>? demandLandedNet = null,
        List<string>? missingByQuantity = null,
        decimal parentNetOutputQty = 0m)
    {
        childUnavailable = false;

        if (!constraints.CrossMaterialParentToChildren.TryGetValue(demandKey, out var children)
            || children.Count == 0)
        {
            return DateTime.MinValue;
        }

        DateTime floor = DateTime.MinValue;
        foreach (var childKey in children)
        {
            if (!demandCompletion.TryGetValue(childKey, out var childEnd))
            {
                childUnavailable = true;
                if (childKey != null) missingChildren?.Add(childKey);
                continue;
            }
            // P1-12：父件消费相对子件完工的滞后时间（分钟），累加到子件完成时间上。
            if (constraints.CrossMaterialLagMinutes.TryGetValue((demandKey, childKey), out var lagMinutes))
            {
                childEnd = childEnd.AddMinutes((double)lagMinutes);
            }
            if (childEnd > floor) floor = childEnd;
        }

        return floor;
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // R08 §二.3 · **插入后邻接重算**（0号位 2026-10-28《R07R08_致1号位更正回复_v1.1_20261028.md》第 3 条
    //   ／《01_正式致1号位_R08_Setup真实占用与邻接优化核查整改_v1.0.md》§二.3）
    //
    // 缺口：`FindSlotWithDynamicSetup` 只解「**前置** Setup（槽起点前产品）+ 当前加工」，
    //   **没有**看「我插进去之后，紧邻我后面的那条 Task 的『前产品』变成了我的物料 ⇒ 它的 Setup 也要变」。
    //   ⇒ 插入后（1）后继的真实占用起点前移、可能压到我身上（合法时窗判定漏了这条）；
    //            （2）后继的 `SetupTime` 字段停留在旧值（邻接未重算）。
    // 本节只补 **Phase4 插入** 这一条链；Phase2（append-only，`ScheduleDemandOperations` 不接收任务表）
    //   与 Phase5 `CompactGaps` 的同类缺口见 2026-10-28 回执的「未完成项」，不在此处硬凑。
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// R08 §二.3：资源级「后继 Task」索引（按**占用起点**升序 + 二分）。
    ///
    /// 为什么必须有它：`EvaluateSuccessorSetup` 若在每次槽查找时线性扫全表，Phase4 的槽查找会退化成
    ///   O(需求数)/次 —— 本文件历次实测都表明 Phase4 的热点就在槽查找（`TryResourceSwitch`），
    ///   42k 需求规模下等于把本身 5 秒级的阶段直接拖成小时级。故**一次建索引、O(log n) 查询**。
    ///
    /// 失效：邻居 Setup 被重算后其占用起点会变（`PlannedStartTime − SetupTime`），索引排序键随之失效
    ///   ⇒ 由 <see cref="Invalidate"/> 标记、下次查询按需重建（只有真的改过值才会重建，代价可忽略）。
    /// </summary>
    private sealed class SuccessorLookup
    {
        private readonly List<FinalTaskDraft> _tasks;
        private Dictionary<int, (DateTime[] Starts, FinalTaskDraft[] Tasks)>? _index;

        public SuccessorLookup(List<FinalTaskDraft> tasks) => _tasks = tasks;

        public List<FinalTaskDraft> Tasks => _tasks;

        public void Invalidate() => _index = null;

        /// <summary>返回该资源上「占用起点 &gt;= time」中最早的一条；没有则 null。</summary>
        public FinalTaskDraft? FindFirstAtOrAfter(int resourceId, DateTime time)
        {
            var index = _index ??= Build();
            if (!index.TryGetValue(resourceId, out var entry)) return null;

            var starts = entry.Starts;
            int lo = 0, hi = starts.Length;
            while (lo < hi)
            {
                var mid = (lo + hi) >> 1;
                if (starts[mid] < time) lo = mid + 1;
                else hi = mid;
            }

            return lo < entry.Tasks.Length ? entry.Tasks[lo] : null;
        }

        private Dictionary<int, (DateTime[] Starts, FinalTaskDraft[] Tasks)> Build()
        {
            var map = new Dictionary<int, (DateTime[], FinalTaskDraft[])>();
            foreach (var group in _tasks.Where(t => t.ResourceId is not null).GroupBy(t => t.ResourceId!.Value))
            {
                var ordered = group
                    .OrderBy(t => t.PlannedStartTime.AddMinutes(-(double)t.SetupTime))
                    .ToArray();
                var starts = ordered
                    .Select(t => t.PlannedStartTime.AddMinutes(-(double)t.SetupTime))
                    .ToArray();
                map[group.Key] = (starts, ordered);
            }
            return map;
        }
    }

    /// <summary>
    /// 0号位 v1.47 §4.1：**按（需求键 × 执行批键）的 Task 索引**（懒建 + 失效）。
    ///
    /// <para>为什么要有它：`ExpandRepairUnits` 原先对**每个需求**都 `foreach` 一遍全域
    /// `ScheduledTasks` 再按 `SourceDraftId` 过滤 ⇒ O(需求数 × 全域 Task 数)。
    /// 0号位 逐字：「回执称局部索引，实际 `ExpandRepairUnits` 仍 foreach 全域 `ScheduledTasks`
    /// 再筛需求；**按 Run/阶段维护真实批索引复用**」。</para>
    ///
    /// <para>失效：与 <see cref="SuccessorLookup"/> 同一纪律 —— Task 被原地替换
    /// （`ScheduledTasks[i] = updatedTask`，见 `:549`）后其时间/量可能变，索引必须置空、
    /// 下次按需重建。只有真的改过值才会重建，代价可忽略。</para>
    /// </summary>
    private sealed class DemandBatchIndex
    {
        private static readonly Dictionary<string, List<FinalTaskDraft>> Empty =
            new(StringComparer.Ordinal);

        private readonly List<FinalTaskDraft> _tasks;
        private Dictionary<string, Dictionary<string, List<FinalTaskDraft>>>? _index;
        // 建表时的 Task 数量：数量一变（新增/删除）就重建 —— 兜住「忘了挂 Invalidate」的修改点。
        private int _builtCount = -1;

        public DemandBatchIndex(List<FinalTaskDraft> tasks) => _tasks = tasks;

        public void Invalidate()
        {
            _index = null;
            _builtCount = -1;
        }

        /// <summary>该需求的「执行批键 → Task 列表」；无 Task 时返回只读空表（不分配）。</summary>
        public Dictionary<string, List<FinalTaskDraft>> ForDemand(string? demandKey)
        {
            if (_index is null || _builtCount != _tasks.Count)
            {
                _index = Build();
                _builtCount = _tasks.Count;
            }
            return demandKey is not null && _index.TryGetValue(demandKey, out var byBatch)
                ? byBatch
                : Empty;
        }

        private Dictionary<string, Dictionary<string, List<FinalTaskDraft>>> Build()
        {
            var map = new Dictionary<string, Dictionary<string, List<FinalTaskDraft>>>(StringComparer.Ordinal);
            foreach (var t in _tasks)
            {
                if (t is null) continue;
                if (string.IsNullOrEmpty(t.SourceDraftId)) continue;
                if (string.IsNullOrEmpty(t.ExecutionBatchDraftKey)) continue;

                if (!map.TryGetValue(t.SourceDraftId!, out var byBatch))
                {
                    map[t.SourceDraftId!] = byBatch =
                        new Dictionary<string, List<FinalTaskDraft>>(StringComparer.Ordinal);
                }

                if (!byBatch.TryGetValue(t.ExecutionBatchDraftKey!, out var list))
                {
                    byBatch[t.ExecutionBatchDraftKey!] = list = new List<FinalTaskDraft>();
                }

                list.Add(t);
            }
            return map;
        }
    }

    /// <summary>
    /// 判定「我把一条 Task 放进 (resourceId, occSlot) 后，同资源**时间上紧邻其后**的那条 Task 会不会被我顶到」。
    ///
    /// 语义（与 <see cref="SetupOptimizer.FindSlotWithDynamicSetup"/> 同源，都走 `ResolveSetupCore` 三层命中）：
    ///   · 后继的 **加工开始时间不变**（`PlannedStartTime` = Setup 之后的加工开始），Setup 变大 ⇒ 占用起点前移；
    ///   · 前移后压进我的占用窗（`&lt; occSlot.End`）⇒ **本槽不合法**，返回该后继的占用末端（调用方跳过整条后继再找）；
    ///   · Setup 不变或变小 ⇒ 无冲突，返回 null。
    ///
    /// 返回 `(BlockUntil, Successor, SetupMinutes)`：无后继时 `(null, null, 0)`；
    /// `BlockUntil` 非 null ＝ 冲突，须从该时刻继续找槽。
    /// ⚠ 本方法**只判定、不改值**（`FinalTaskDraft` 全字段 `init`）；改值见 <see cref="ApplySuccessorSetupRewrites"/>。
    /// </summary>
    private static (DateTime? BlockUntil, FinalTaskDraft? Successor, decimal SetupMinutes) EvaluateSuccessorSetup(
        int resourceId,
        TimeWindow occSlot,
        int materialId,
        ConstraintContext constraints,
        SuccessorLookup successorLookup)
    {
        // 后继 = 该资源上「占用起点 >= 我这条占用窗末端」中最早的一条（索引按占用起点升序 ⇒ 二分）
        var successor = successorLookup.FindFirstAtOrAfter(resourceId, occSlot.End);

        if (successor is null) return (null, null, 0m);

        // 部门键域与 Phase4 落码同源：`FinalTaskDraft` 无部门字段 ⇒ 按「物料 + Stage」反查。
        var successorDept = SetupOptimizer.LookupDepartment(
            constraints.DepartmentByMaterialStage, successor.MaterialId, successor.StageCode);

        var resolution = SetupOptimizer.ResolveSetupCore(
            successor.OperationCode, successorDept, successor.StageCode, resourceId,
            materialId, successor.MaterialId,
            constraints.SetupExactRules, constraints.SetupDefaultRules);

        if (resolution.SetupMinutes <= successor.SetupTime)
        {
            return (null, successor, resolution.SetupMinutes);
        }

        var grownStart = successor.PlannedStartTime.AddMinutes(-(double)resolution.SetupMinutes);
        return grownStart < occSlot.End
            ? (successor.PlannedEndTime, successor, resolution.SetupMinutes)   // 顶到我身上 ⇒ 本槽不合法
            : (null, successor, resolution.SetupMinutes);
    }

    /// <summary>
    /// 带「插入后邻接校验」的槽查找：与 `FindForwardSlot` 同源，只是候选槽先过一遍
    /// <see cref="EvaluateSuccessorSetup"/>；若会顶到后继，就整条跳过该后继继续往后找。
    /// 无后继 / 无冲突 ⇒ 行为与直接调用 `FindForwardSlot` **逐位一致**。
    /// </summary>
    private static TimeWindow? FindSlotAvoidingSuccessorSetup(
        DateTime floor,
        TimeSpan totalDuration,
        int resourceId,
        int materialId,
        ConstraintContext constraints,
        Dictionary<int, List<TimeWindow>> resourceOccupancy,
        SuccessorLookup successorLookup,
        DateTime planningEnd)
    {
        var from = floor;

        // 上界：一条资源上与候选槽冲突的后继数有限，64 次足够；超出按「无槽」处理（保守，不硬塞）。
        for (var guard = 0; guard < 64; guard++)
        {
            var candidate = FindForwardSlot(from, totalDuration, resourceId, constraints, resourceOccupancy, planningEnd);
            if (candidate is not TimeWindow slot) return null;

            var (blockUntil, _, _) = EvaluateSuccessorSetup(resourceId, slot, materialId, constraints, successorLookup);
            if (blockUntil is null) return slot;

            from = blockUntil.Value;
        }

        return null;
    }

    /// <summary>
    /// R08 §二.3「Task 插删移换后两侧邻接重算」的**落值**部分：
    /// 把本轮已接纳插入所影响的同资源后继 Task 的 `SetupTime` 写成重解析值，并同步占用图。
    ///
    /// `FinalTaskDraft` 全字段 `init` ⇒ 只能整只重建；字段表与本文件既有重建样板（`RepairWithPropagation`
    ///   的 `updatedTask`）逐字对齐，并**补回**该样板漏拷的 `Duration`（29 个属性一个不漏）。
    ///   身份键 `FinalDraftId` 原样带走（下游按它归属份额 / 快照）。
    ///
    /// 只在**整个修复单元全部落定后**调用：单元失败 ⇒ 邻居旧对象原样保留，不会留下半改状态。
    /// </summary>
    /// <summary>
    /// 测试钩子（K07/R08）：暴露「插入后邻接校验」的槽查找，纯读、不改任务或占用。
    /// <para>生产调用链不变；仅供 `LPS.APS.Tests` 对「后继 Setup 增大会顶到我 ⇒ 跳过该后继继续找」取证。</para>
    /// </summary>
    internal static TimeWindow? FindSlotAvoidingSuccessorSetupForTest(
        DateTime floor,
        TimeSpan totalDuration,
        int resourceId,
        int materialId,
        ConstraintContext constraints,
        Dictionary<int, List<TimeWindow>> resourceOccupancy,
        List<FinalTaskDraft> tasks,
        DateTime planningEnd)
    {
        var successorLookup = new SuccessorLookup(tasks);
        return FindSlotAvoidingSuccessorSetup(
            floor, totalDuration, resourceId, materialId, constraints,
            resourceOccupancy, successorLookup, planningEnd);
    }

    /// <summary>
    /// 测试钩子（K06 v1.47 §3 第三项「两侧 Setup」）：暴露**后继侧** Setup 的重解析结果。
    ///
    /// <para>为什么需要：`FindSlotAvoidingSuccessorSetup` 只回答「这个槽会不会顶到后继」，
    /// 拿不到「后继的 Setup 应该改成多少」。而一次真实物理移动**两侧都要改**：
    /// 前侧 = 本 Task 自己的 Setup（`FindSlotWithDynamicSetup` 已处理）；
    /// 后侧 = 同资源紧邻后继的 Setup（前序物料换了 ⇒ 换型时间变了）。
    /// 只改前侧 ⇒ 后继仍按旧物料的换型时间占资源，占用图与任务表**不一致**。</para>
    ///
    /// <para>⚠ 纯判定、不改值（`FinalTaskDraft` 全字段 `init`）；落值仍走
    /// <see cref="ApplySuccessorSetupRewritesForTest"/>。</para>
    /// </summary>
    internal static (string? SuccessorId, decimal SetupMinutes) EvaluateSuccessorSetupForTest(
        int resourceId,
        TimeWindow occSlot,
        int materialId,
        ConstraintContext constraints,
        List<FinalTaskDraft> tasks)
    {
        var successorLookup = new SuccessorLookup(tasks);
        var (_, successor, setupMinutes) =
            EvaluateSuccessorSetup(resourceId, occSlot, materialId, constraints, successorLookup);
        return (successor?.FinalDraftId, setupMinutes);
    }

    /// <summary>
    /// 测试钩子（K07/R08）：把后继 Setup 重算值落到任务与占用图，验证「占用起点同步」。
    /// <para>生产调用方仍是 `TryResourceSwitchOnGraph`；本钩子不改变其行为。</para>
    /// </summary>
    internal static void ApplySuccessorSetupRewritesForTest(
        List<FinalTaskDraft> tasks,
        Dictionary<int, List<TimeWindow>> resourceOccupancy,
        IReadOnlyList<(string FinalDraftId, decimal SetupMinutes)> rewrites,
        K06RepairUnitTransaction? unitTx = null)
    {
        var successorLookup = new SuccessorLookup(tasks);
        var resolved = new List<(FinalTaskDraft Task, decimal SetupMinutes)>(rewrites.Count);
        foreach (var (finalDraftId, setupMinutes) in rewrites)
        {
            var task = tasks.FirstOrDefault(
                t => string.Equals(t.FinalDraftId, finalDraftId, StringComparison.Ordinal));
            if (task is not null) resolved.Add((task, setupMinutes));
        }

        ApplySuccessorSetupRewrites(resolved, successorLookup, resourceOccupancy, unitTx);
    }

    private static bool ApplySuccessorSetupRewrites(
        List<(FinalTaskDraft Task, decimal SetupMinutes)> rewrites,
        SuccessorLookup successorLookup,
        Dictionary<int, List<TimeWindow>> resourceOccupancy,
        K06RepairUnitTransaction? unitTx = null)
    {
        if (rewrites.Count == 0) return true;

        var scheduledTasks = successorLookup.Tasks;
        var changed = false;

        // 同一后继可能被多次插入先后命中 ⇒ 以**最后一次**解析值为准（时间序即注册序）。
        var byDraftId = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var (task, setupMinutes) in rewrites)
        {
            byDraftId[task.FinalDraftId] = setupMinutes;
        }

        foreach (var kvp in byDraftId)
        {
            var index = scheduledTasks.FindIndex(t => string.Equals(t.FinalDraftId, kvp.Key, StringComparison.Ordinal));
            if (index < 0) continue;

            var task = scheduledTasks[index];
            if (kvp.Value == task.SetupTime) continue;

            var oldOccStart = task.PlannedStartTime.AddMinutes(-(double)task.SetupTime);
            var newOccStart = task.PlannedStartTime.AddMinutes(-(double)kvp.Value);
            var writtenWindow = new TimeWindow(newOccStart, task.PlannedEndTime);

            // ── 2026-12-12（0号位 v1.9 I-3-2）：**只见真实窗、只登真实写集** ──
            //   ① 找不到原占用的实际窗 / 有多处歧义 ⇒ **安全失败**（返回 false，由调用方整体回滚），
            //      不得把“计划要换的窗”当写集、也不得只 Clone Task 假装完成；
            //   ② 只有**实际替换成功**后才登记（原窗 + 实际写入窗），供回滚按真值逆序恢复。
            if (task.ResourceId is int rid)
            {
                if (!resourceOccupancy.TryGetValue(rid, out var windows))
                {
                    return false;
                }

                // 2026-12-12（0号位 v1.9 I-3-2）：按**真实占用身份**找原窗，而不是「PlannedStart − Setup」硬算：
                //   锁定锚点的窗来自 ExecutionConstraint（起点含 Setup），与任务自身 SetupTime 未必相等。
                //   判据：同资源上 End == 任务 PlannedEndTime，且 Start ≤ PlannedStartTime（Setup 只会前移起点）；
                //   必须**唯一**命中，多命中/零命中 ⇒ 不猜，交调用方安全回滚。
                var foundIndex = -1;
                var foundCount = 0;
                for (var w = 0; w < windows.Count; w++)
                {
                    if (windows[w].End == task.PlannedEndTime && windows[w].Start <= task.PlannedStartTime)
                    {
                        if (foundIndex < 0) foundIndex = w;
                        foundCount++;
                    }
                }

                if (foundIndex < 0 || foundCount > 1)
                {
                    return false;   // 缺失/歧义 ⇒ 不猜，交调用方安全回滚
                }

                var originalWindow = windows[foundIndex];
                windows.RemoveAt(foundIndex);
                AddOccupancyWindowSorted(resourceOccupancy, rid, writtenWindow);

                scheduledTasks[index] = CloneTaskWithSetup(task, kvp.Value);
                unitTx?.RecordSuccessorRewrite(task.FinalDraftId, task, originalWindow, writtenWindow);
                changed = true;
                continue;
            }

            scheduledTasks[index] = CloneTaskWithSetup(task, kvp.Value);
            unitTx?.RecordSuccessorRewrite(task.FinalDraftId, task, default, default);
            changed = true;
        }

        // 占用起点变了 ⇒ 后继索引的排序键失效，下次查询重建。
        if (changed) successorLookup.Invalidate();
        return true;
    }

    /// <summary>
    /// 整只重建 Task 并替换 `SetupTime`（其余 28 个属性逐字拷贝）。
    /// ⚠ 新增 `FinalTaskDraft` 字段时**必须**同步本方法，否则该字段在「邻居重算」路径上被静默清零
    ///   （历史事故：`OperationSeq`、`EffectiveProcessMinutes`、`ExecutionBatchDraftKey` 均在此栽过）。
    /// </summary>
    private static FinalTaskDraft CloneTaskWithSetup(FinalTaskDraft task, decimal setupMinutes)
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
            ResourceId = task.ResourceId,
            ResourceCode = task.ResourceCode,
            RouteCode = task.RouteCode,
            PathId = task.PathId,
            Quantity = task.Quantity,
            PlannedProcessQty = task.PlannedProcessQty,
            UOM = task.UOM,
            PlannedStartTime = task.PlannedStartTime,
            PlannedEndTime = task.PlannedEndTime,
            SetupTime = setupMinutes,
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

    /// <summary>
    /// 获取物料最早可用时间
    /// 文档：§四 4.6、§十二 Stage overlap
    /// P0-05修复：支持多段Quantity-Time，根据所需数量确定可用时间，并验证总量是否足够
    /// P1-05：internal static 供 Phase5 Gap Compaction 复用。
    /// </summary>
    internal static DateTime GetMaterialEarliestTime(
        long allocationSequence,
        decimal requiredQuantity,
        ConstraintContext constraints,
        DateTime planningStart,
        out bool isSufficient,
        DateTime dynamicMaterialFloor = default)
    {
        isSufficient = true;

        if (constraints.MaterialAvailability.TryGetValue(allocationSequence, out var segments) && segments.Count > 0)
        {
            // 0号位 v1.5（2026-11-19）：`UNRESOLVED` / `SH_TIME_UNRESOLVED` / `SH_LINKED` 的时点
            //   必须由**已排 Task 推导**（`dynamicMaterialFloor`），不得把计划期末上界/计划期起点占位当可用；
            //   下界不可得 ⇒ 显式判不足（缺边不得假齐套）。
            DateTime Effective(MaterialAvailabilitySegment s)
                => s.NeedsTaskDerivedTime
                    ? (dynamicMaterialFloor > DateTime.MinValue ? dynamicMaterialFloor : DateTime.MaxValue)
                    : s.AvailableTime;

            // P0-05修复：累计可用数量，找到满足需求数量的最早时间
            decimal accumulated = 0m;
            foreach (var segment in segments.OrderBy(Effective))
            {
                accumulated += segment.Quantity;
                if (accumulated >= requiredQuantity)
                {
                    var effective = Effective(segment);
                    if (effective == DateTime.MaxValue)
                    {
                        isSufficient = false;
                        return dynamicMaterialFloor > DateTime.MinValue ? dynamicMaterialFloor : planningStart;
                    }
                    return effective > dynamicMaterialFloor ? effective : dynamicMaterialFloor;
                }
            }

            // P0-05修复：所有段累计仍不足需求量，标记不足并返回最后一段时间
            isSufficient = false;
            var lastTime = segments.Max(Effective);
            if (lastTime == DateTime.MaxValue)
                lastTime = dynamicMaterialFloor > DateTime.MinValue ? dynamicMaterialFloor : planningStart;
            return lastTime > dynamicMaterialFloor ? lastTime : dynamicMaterialFloor;
        }
        return planningStart > dynamicMaterialFloor ? planningStart : dynamicMaterialFloor;
    }

    /// <summary>
    /// 获取工序的合格资源列表
    /// </summary>
    private List<int> GetEligibleResources(
        int materialId,
        OperationNode operation,
        ConstraintContext constraints)
    {
        // 第4轮C1修复：索引加入MaterialId
        // 0号位 2026-09-29 裁决 §5.3 落实：键升为强类型 EligibilityLookupKey，**补上 ProductionDepartmentId**
        // （旧键写死 "DEFAULT" 且无部门 ⇒ 两个部门的同名工序资格被合并 ⇒ 跨部门串资源）。
        // ⚠ 契约 OperationResourceEligibility **无 StageCode 字段**，无法再细到 Stage（残留见键类型注释）。
        var key = new EligibilityLookupKey(
            materialId, operation.ProductionDepartmentId, operation.RouteCode, operation.PathId, operation.OperationCode);

        if (constraints.OperationResourceEligibility.TryGetValue(key, out var resources))
        {
            return resources;
        }
        return new List<int>();
    }

    /// <summary>
    /// P1-01：旧版 Phase4 专用「只认 Id」的软偏好排序已**移除**，统一改调
    /// <see cref="PhaseTwoInitialScheduler.OrderResourcesByPreference"/>（同时消费 Code + Id + P1-02 作用域）。
    /// </summary>

    /// <summary>
    /// 正排寻找时间槽
    /// P1-05：internal static 供 Phase5 Gap Compaction 复用（同一套日历感知槽查找，不另建）。
    /// </summary>
    internal static TimeWindow? FindForwardSlot(
        DateTime earliestStart,
        TimeSpan duration,
        int resourceId,
        ConstraintContext constraints,
        Dictionary<int, List<TimeWindow>> resourceOccupancy,
        DateTime planningEnd)
    {
        // ── 2026-11-26（0号位 v1.8 §1）：**资源未知 / 引用坏 ⇒ 不得以空占用放行** ──
        //   ⚠ 与 Phase2 的判据**故意不同**：Phase4 的占用表由 `BuildResourceOccupancy`
        //     按**已有 Task** 建键（`PhaseFourLocalRepair.cs:1455`），**空闲资源天然无键**
        //     ⇒ 这里**不能**用「占用表无键」当拒绝依据（否则所有空资源都会被拒，属重大回归）。
        //   故只看「该资源本次载荷有没有下发定义」：未下发 ⇒ 引用坏/未知 ⇒ 拒绝；
        //   已下发但无键 ⇒ **合法空集**（该资源确实还没排任何 Task）⇒ 放行。
        //   ⚠ r14490（0号位 v1.13 复核）：开关改为 `ResourcesPayloadPresent` —— `Resources == null`（旧夹具）
        //     才不启用；`Resources == []`（显式空 = 漏装）**启用**，逐个按「资源未知」拒绝。
        if (constraints.ResourcesPayloadPresent
            && !constraints.DefinedResourceIds.Contains(resourceId))
        {
            SolverDiagnostics.CountUnknownResourceRefusal();
            return null;
        }

        if (!constraints.ResourceCalendars.TryGetValue(resourceId, out var calendar) || calendar.Count == 0)
        {
            return null;
        }

        // 0号位裁决（2026-09-12）：无末期限制 —— 正排不再被 planningEnd 截断，
        // 只受资源日历窗口约束。与 Phase2.FindForwardSlot 口径一致。
        //
        // ── 2026-10-20 第五刀（Phase2 同款，此处为 Phase4/Phase5 侧）──
        //   旧实现**每次调用**都 `calendar.OrderBy(w => w.Start)`：O(C log C) + 一次分配，
        //   而日历在 `PhaseOneConstraintBuilder.BuildResourceCalendars:1231-1244` 里
        //   **建的时候就已经 `OrderBy(slot => slot.Start)`**（`:1238`），
        //   且 `ResourceCalendars` 全仓只有 `:1243` 一处整体赋值、求解内一律只读
        //   （grep 复核：其余 10 处命中全是 `TryGetValue`）⇒ 这次排序纯属白做。
        //   `OrderBy` 是**稳定**排序：对**已升序**的序列排序后逐元素相同 ⇒ 直接按原序遍历，
        //   结果与旧实现**逐位一致**，零行为变化。
        //   （5 个调用方：本文件 `:321`/`:1126`/`:1590`、`PhaseFiveCompression.cs:783`、
        //     单测 `ResourceEfficiencyTests.cs:436/443`；签名与可见性均未改。）
        // ── 2026-10-20 二十五年刀：有序自检**整趟只做一次**（原先每个日历窗各做一次 O(W) 自检）──
        //   24 次定位实测（16k 档）：Phase4 全部 5,496 ms 里 `Phase4TrySwitch` 占 5,424 ms
        //   （3,082 次 × 1,760 µs），Prep 只有 4 ms ⇒ 主体就是本条路径上的槽查找。
        //   本方法每个 (工序 × 合格资源) 调一次，内部再按日历窗逐个 `FindFirstAvailableSlot`；
        //   而后者每次都要 O(W) 自检 + **从下标 0 起整趟线性扫**（W≈8,673）⇒ 单次约 17 µs。
        //   现改为：自检提到循环外（一趟一次），且扫描起点用二分定位。
        //   **等价性**：① 自检与 `OrderBy` 回落逻辑逐字保留（只是次数变少，有序分支结果不变）；
        //     ② 扫描起点之前的窗必满足 `Start < windowStart`，其 `occ.Start >= cursor + duration` 恒假
        //        ⇒ 原实现里对它们唯一可能的动作是 `cursor = max(cursor, occ.End)`；
        //        故只需从「第一个 `End > windowStart` 的窗」起扫（`Start >= windowStart` 的二分位再向前回溯），
        //        被跳过的窗 `End <= windowStart <= cursor` ⇒ 对 cursor **零影响**，结果逐位一致。
        var occupied = resourceOccupancy.TryGetValue(resourceId, out var occList) ? occList : null;
        // 2026-12-09（G5）：有序自检本身单独计时（纯观测，未开作用域零开销）。
        long swSortedCheck = SolverDiagnostics.HotspotStart();
        var occupiedAscending = occupied is null || IsAscendingIncremental(occupied);
        SolverDiagnostics.HotspotEnd(swSortedCheck, SolverDiagnostics.Hotspot.OccSortedCheck);
        if (occupied is not null && !occupiedAscending)
        {
            // ── 2026-10-28：顺序**原地写回**（原实现把排好序的副本丢掉 ⇒ 每次调用都白排一遍）──
            //   实测（PV190，42,501 需求）：Phase4 20/20 栈采样落在 `RepairUnscheduledDemands`，
            //   其中 18/20 在 `SetupOptimizer.FindSlotWithDynamicSetup`→`TryResourceSwitch`→本方法，
            //   **13/20（65% 的采样）直接停在本行的 `OrderBy().ToList()`**。
            //   机制：占用表由 `BuildResourceOccupancy:1004` 按 **Task 列表顺序**追加 ⇒ 建出来就无序；
            //   而这里每次调用都重排一遍、结果只赋给**局部变量** `occupied` 就扔 ⇒ 下次进来又发现无序、又重排。
            //   一个资源几千个占用窗 × 几百万次调用 ⇒ 白白重排几百万遍。
            //   ⚠ **不能换对象**：`PhaseFiveCompression.CompactGaps:974` 会先取走 `windows` 引用，
            //     跨过本次调用之后才回填（`:984`/`:1011`）；若此处把字典项换成新列表，
            //     那边就是往一个**已脱离字典**的列表里 `Add` ⇒ 占用表丢窗 ⇒ 后续 Task 被错误前拉压实。
            //     故用 `Clear + AddRange` **原地重排，列表实例不变**。
            //   等价性：`OrderBy` 是**稳定**排序；本方法原本就只在「非升序」时才排，排完写回后
            //     后续调用走「已升序」跳过分支，而「已升序」序列与其稳定排序输出逐元素相同
            //     ⇒ 与旧实现逐元素一致。
            var sortedByStart = occupied.OrderBy(w => w.Start).ToList();
            occupied.Clear();
            occupied.AddRange(sortedByStart);
            // 2026-12-09（G5）：重排后立即标记已核，避免下一次调用再整趟重扫。
            MarkSorted(occupied);
        }

        // ── 2026-12-02（K07 生产候选适配器，v2.8 §2.2「再 P4/P5」）：受控入口 ──
        //   Off（默认）⇒ 完全不进本分支，下方日历循环与改前逐字相同。
        //   非 Off ⇒ 由统一原语给出候选；**P4/P5 恒不跨窗**（与 P2 同口径），
        //   跨窗救援仍走本方法末尾的 `AllowCrossWindowSlot` + `CrossWindowSlotLocator`。
        if (constraints.K07AdapterMode != K07AdapterMode.Off)
        {
            var adapterOutcome = K07SlotAdapter.LocateForward(
                earliestStart, duration, resourceId, calendar, occupied);
            constraints.K07AdapterSession?.RecordForward(null, adapterOutcome);

            if (adapterOutcome.Slot.HasValue)
            {
                return adapterOutcome.Slot;
            }

            return constraints.AllowCrossWindowSlot
                ? CrossWindowSlotLocator.Locate(calendar, earliestStart, duration, occupied, resourceId, allowBoundedRescue: true)
                : null;
        }

        foreach (var calWindow in calendar)
        {
            if (calWindow.End <= earliestStart) continue;

            var windowStart = calWindow.Start > earliestStart ? calWindow.Start : earliestStart;
            var windowEnd = calWindow.End;

            if (windowEnd - windowStart < duration) continue;

            var slot = FindFirstAvailableSlot(windowStart, duration, occupied);
            if (slot.HasValue && slot.Value.End <= windowEnd)
            {
                return slot;
            }
        }

        // ── PV195 跨窗（2026-10-29）：上面的**单窗循环一行未动**，默认也**不加**跨窗 ──
        //   只有 `RepairUnscheduledDemands` 对「常规修复一个 Task 都没排出」的执行批做**一次**重试时，
        //   才临时把 `constraints.AllowCrossWindowSlot` 置 true 放行到这里
        //   ⇒ 今天能排下的结果一个都不动，跨窗只救今天出来 0 个 Task 的那类需求。
        //   闸门还有第二层（`CrossWindowSlotLocator` 内部）：原口径「时长 > 该资源最长日历窗」才真跨；
        //   ── 0号位 裁决 v1.2 §4 G（已批准，2026-12-16）：本处显式放行 `allowBoundedRescue:true`，
        //     扩大到「时长≤最长窗但**每个单窗连续空档都装不下**、跨 OFF 累计确实够」的同资源同批救援；
        //     任一单窗仍装得下 ⇒ Locator 内 AnySingleWindowFits 守卫交回单窗（原单窗结果逐位不变）。
        //     外层 AllowCrossWindowSlot 仍只在「常规修复 0 Task」重试置 true ⇒ 已合法计划一个都不动。
        //   返回窗是真实墙钟一段，`End − Start` 大于有效加工；本文件与 Phase5 的**有效加工**消费点
        //   早已改走 `EffectiveProcessMinutes`（见 `:363` 注释），占用口径仍用原算式。
        return constraints.AllowCrossWindowSlot
            ? CrossWindowSlotLocator.Locate(calendar, earliestStart, duration, occupied, resourceId, allowBoundedRescue: true)
            : null;
    }

    /// <summary>
    /// 在窗口内找第一个空闲槽
    /// P1-05：internal static 供 FindForwardSlot 静态化后继续调用。
    /// </summary>
    private static TimeWindow? FindFirstAvailableSlot(
        DateTime windowStart,
        TimeSpan duration,
        List<TimeWindow>? occupied)
    {
        if (occupied is null)
        {
            return new TimeWindow(windowStart, windowStart + duration);
        }

        // ── 2026-10-20 二十五年刀：**二分定位扫描起点**（有序自检已由 `FindForwardSlot` 整趟做一次）──
        //   旧实现从下标 0 起整趟线性扫（W≈8,673 ⇒ 每次约 8.7 µs，且每个日历窗都付一次）。
        //   等价性见 `FindForwardSlot` 的注释：起点之前的窗 `Start < windowStart`
        //   ⇒ 判断恒假、`cursor` 只在 `occ.End > windowStart` 时才被抬升
        //   ⇒ 从「第一个 `Start >= windowStart` 的二分位」**向前回溯到不再有 `End > windowStart`** 起扫，
        //      结果与整趟扫描逐位一致。
        //   `FindFirstAvailableSlot` 是 private，调用方只有本文件 `FindForwardSlot`。
        // ── 2026-10-26 第十一刀：此处曾与 `PhaseTwoInitialScheduler` 同改「二分跳窗」，**实测反向优化，已回滚** ──
        //   实测与理由见 `PhaseTwoInitialScheduler.FindFirstAvailableSlot` 处的注释：
        //   顺序前扫（预取命中）优于随机二分的 cache miss；不建索引则「跳过连续窗」省不下内存访问。
        int lo = 0, hi = occupied.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) >> 1;
            if (occupied[mid].Start < windowStart) lo = mid + 1;
            else hi = mid;
        }

        var start = lo;

        // ── 2026-11-16（PV 999507 根因·第二道防线）：回退**跳过零时长窗** ──
        //   原条件只看 `End > windowStart`，默认「窗互不重叠 ⇒ End 单调」。
        //   零时长窗 `[X, X]` 与真实窗 `[X, X+45m]` 同起点时，End 序列变成 `…X, X+45m, X…`，
        //   回退一步就停在零时长窗上（其 End 不大于 windowStart）⇒ 真实窗被整个跳过。
        //   写入侧已不再登记零时长窗（见 `AddOccupancyWindowSorted`），这里是**防御性**第二道：
        //   即便占用表由别处塞进零时长窗（历史快照、外部阻挡、锁定继承），回退也不会漏掉真实窗。
        while (start > 0
               && (occupied[start - 1].End > windowStart
                   || occupied[start - 1].End <= occupied[start - 1].Start))
        {
            start--;
        }

        var cursor = windowStart;

        for (var i = start; i < occupied.Count; i++)
        {
            var occ = occupied[i];
            if (occ.Start >= cursor + duration)
            {
                return new TimeWindow(cursor, cursor + duration);
            }
            cursor = occ.End > cursor ? occ.End : cursor;
        }

        return new TimeWindow(cursor, cursor + duration);
    }

    /// <summary>
    /// 2026-10-20 第五刀（Phase4/Phase5 侧）：占用窗列表是否已按 `Start` 非递减。
    /// 只做 O(W) 自检，**不改表**（调用方只读）——有序即免掉一次 `OrderBy(...).ToList()` 的排序与分配；
    /// 无序则调用方回落到原实现，行为不变。
    /// </summary>
    private static bool IsAscendingByStart(List<TimeWindow> windows)
    {
        for (int i = 1; i < windows.Count; i++)
        {
            if (windows[i].Start < windows[i - 1].Start) return false;
        }

        return true;
    }

    /// <summary>
    /// 每条占用列表的「已核有序水位」：上次核到哪、末元素是什么。
    /// <para>按**列表实例**弱引用存放（求解结束后自动回收，不延长生命周期）。</para>
    /// </summary>
    private sealed class SortedWatermark
    {
        public int Count;
        public long LastStartTicks = long.MinValue;
        public long LastEndTicks = long.MinValue;
    }

    private static readonly ConditionalWeakTable<List<TimeWindow>, SortedWatermark> _sortedWatermarks = new();

    /// <summary>
    /// **增量有序自检**（2026-12-09，G5）——与 <see cref="IsAscendingByStart"/> **判定等价**，只少扫已核过的前缀。
    ///
    /// <para><b>为什么可以少扫</b>：占用列表的写入方只有三类 ——
    /// ① `AddOccupancyWindow`（有序插入）；② 建表（可能无序，首次进来在此修正一次）；
    /// ③ `PhaseFiveCompression.CompactGaps`（摘除自身窗后按有序插入加回，见该处注释）。
    /// 三者都只在**尾部增长或整体删短**，不重排已有前缀
    /// ⇒ 「前缀已核有序 + 新尾部递增」⇒ 整表有序。</para>
    ///
    /// <para><b>不靠猜的兜底</b>：数量未变时还会比对**末元素**（起点/终点 ticks）；
    /// 末元素变了（CompactGaps 摘+加同一数量）⇒ 退回整趟重核。
    /// 数量变短 ⇒ 水位清零重核。**任何一处不符都退回整趟扫描**，不会把无序表当有序。</para>
    ///
    /// <para>返回 false 时调用方仍按原逻辑**原地重排**（语义与改前逐字一致）。</para>
    /// </summary>
    private static bool IsAscendingIncremental(List<TimeWindow> windows)
    {
        if (windows.Count <= 1)
        {
            MarkSorted(windows);
            return true;
        }

        var mark = _sortedWatermarks.GetValue(windows, _ => new SortedWatermark());
        var last = windows[windows.Count - 1];
        var lastStart = last.Start.Ticks;
        var lastEnd = last.End.Ticks;

        // 数量或末元素与上次不一致 ⇒ 无法证明前缀仍有效 ⇒ 整趟重核。
        var canTrustPrefix = mark.Count > 0
                             && mark.Count <= windows.Count
                             && mark.LastStartTicks == lastStart
                             && mark.LastEndTicks == lastEnd;

        var from = canTrustPrefix ? mark.Count - 1 : 0;
        for (var i = from + 1; i < windows.Count; i++)
        {
            if (windows[i].Start < windows[i - 1].Start)
            {
                mark.Count = 0;
                return false;
            }
        }

        MarkSorted(windows);
        return true;
    }

    private static void MarkSorted(List<TimeWindow> windows)
    {
        var mark = _sortedWatermarks.GetValue(windows, _ => new SortedWatermark());
        mark.Count = windows.Count;
        if (windows.Count > 0)
        {
            var last = windows[windows.Count - 1];
            mark.LastStartTicks = last.Start.Ticks;
            mark.LastEndTicks = last.End.Ticks;
        }
        else
        {
            mark.LastStartTicks = long.MinValue;
            mark.LastEndTicks = long.MinValue;
        }
    }

    /// <summary>
    /// 创建 FinalTaskDraft
    /// 文档：§四 4.2、§五 5.1、§十六 Firm/Frozen/Execution 继承
    /// Task.Quantity = NetOutputQty（净合格产出）
    /// TaskType 继承 Demand 的 Firm/Frozen/Execution 标记
    /// </summary>
    private FinalTaskDraft CreateTask(
        LogicalProductionDemand demand,
        OperationNode operation,
        int resourceId,
        DateTime start,
        DateTime end,
        decimal effectiveProcessMinutes,  // Duration-1：有效加工分钟（调用方已算好的 adjustedDuration，**本处不重算**）
        decimal setupMinutes,     // item1 接线（阶段二）：规则解析出的换型分钟
        ConstraintContext constraints,
        string batchDraftKey,     // P0-03：**本批真实归批键**（调用方逐批传入，不由 LogicalDemandKey 反推）
        string? setupSource = null)  // SetupSource 填充（v1.2/5号位 值契约）：SetupOutcome → 大写 5 值
    {
        // P0-16修复：V1新生成的都是生产Task，统一使用PRODUCTION
        // UNLOCATED、无PI等作为独立标识/来源事实，不增加新TaskType
        string taskType = "PRODUCTION";

        // P0-04修复：补齐FinalTaskDraft必需字段，Duration已使用 StandardDuration × PlannedProcessQty ÷ CapacityFactor

        return new FinalTaskDraft
        {
            FinalDraftId = Guid.NewGuid().ToString(),
            SourceDraftId = demand.LogicalDemandKey,
            MaterialId = demand.MaterialId,
            FactoryId = demand.FactoryId,
            StageCode = operation.StageCode ?? string.Empty,
            OperationCode = operation.OperationCode,
            TaskType = taskType,
            ResourceId = resourceId,
            ResourceCode = GetResourceCode(resourceId, constraints),
            RouteCode = operation.RouteCode,
            PathId = operation.PathId,
            Quantity = demand.NetOutputQty,
            PlannedProcessQty = demand.PlannedProcessQty,
            UOM = demand.UOM ?? string.Empty,
            PlannedStartTime = start,
            PlannedEndTime = end,
            // Duration-1：有效加工 = 调用方算出的 adjustedDuration；**不在此重算**（本 DTO 无 StandardDuration/CapacityFactor）
            EffectiveProcessMinutes = effectiveProcessMinutes,
            SetupTime = setupMinutes,   // item1 接线：规则值（RoutingOperation.SetupTime 已废止，v1.2 §1.2）
            SetupSource = setupSource,  // SetupSource 填充：SetupOutcome → 大写 5 值（2号位 原样落库）
            Priority = demand.DemandSequence,
            IsVirtual = false,
            // v1.6 §1：FinalTask 必须原样回传 ContinuationKey + 归批键（局部修复/拆分新建的 Task 同样要带）。
            // P0-02：批键**不由 Route/Path 派生**（键域 = (需求键, 批序号)）——
            //   重建的 Task 属**同一执行批**，必须复用 Phase2 为该批发出的键（否则同一批被劈成两个键）。
            ContinuationKey = demand.ContinuationKey,
            // P0-03：批键**逐批由调用方传入**（本批真实键）——不再从 LogicalDemandKey 反推首批键
            //   （多批时反推会把 Batch-002 的修复结果写回 Batch-001 的键）。
            ExecutionBatchDraftKey = batchDraftKey
        };
    }

    /// <summary>
    /// P1-08修复：资源编码回填（ResourceId → ResourceCode）。
    /// 查不到时返回空串，不抛异常（资源定义缺省时 FinalTaskDraft.ResourceCode 留空，2号位落库兜底）。
    /// </summary>
    private static string GetResourceCode(int resourceId, ConstraintContext constraints)
        => constraints.ResourceCodes.TryGetValue(resourceId, out var code) ? code : string.Empty;

    /// <summary>
    /// P0-04修复：获取资源产能系数
    /// 第4轮C1修复：索引加入MaterialId
    /// </summary>
    private decimal? GetCapacityFactor(int materialId, OperationNode operation, int resourceId, ConstraintContext constraints)
    {
        // 0号位 2026-09-29 裁决 §5.3 落实：与 GetEligibleResources 同步升维（键补 ProductionDepartmentId）
        var key = new EligibilityLookupKey(
            materialId, operation.ProductionDepartmentId, operation.RouteCode, operation.PathId, operation.OperationCode);
        if (constraints.ResourceCapacityFactors.TryGetValue(key, out var resourceFactors))
        {
            if (resourceFactors.TryGetValue(resourceId, out var capacityFactor))
            {
                return capacityFactor;
            }
        }
        // 第5轮修复：CapacityFactor查不到时返回null，不静默使用1.0
        return null;
    }

    /// <summary>
    /// P0-17修复：获取工序间的Lag时间（分钟）
    /// 应用Routing LagTime到工序间时间依赖
    /// 第4轮审核修正：Dependencies按ToOperationCode存储，应查toOperationCode
    /// 0号位 2026-09-29 裁决 §5.3：节点身份升维为 (StageCode, OperationCode)，
    ///   出入参由 string operationCode 改为 OperationNodeKey，避免同码跨 Stage 时取到错误边的 LagTime。
    /// </summary>
    private decimal GetLagTime(OperationNodeKey fromNode, OperationNodeKey toNode, RoutingGraph routingGraph)
    {
        // Dependencies结构：Key=To节点, Value=该To的所有前驱边
        // 应查找toNode的前驱边列表，找到From匹配的边
        if (routingGraph.Dependencies.TryGetValue(toNode, out var edges))
        {
            // 找到从fromNode来的边
            var edge = edges.FirstOrDefault(e => e.From == fromNode);
            if (edge != null)
            {
                return edge.LagTime;
            }
        }
        return 0m; // 默认无延迟
    }

    /// <summary>
    /// 仅供 `LPS.APS.Tests`（`InternalsVisibleTo`）：暴露 <see cref="TrySplitOperation"/>，
    /// 供 **P0-02**「5 拆 2 份 ⇒ 2+3，工时必须按各份自己的投入量算，不得均分」直接反证。
    /// 生产路径不变。
    /// </summary>
    internal List<FinalTaskDraft> TrySplitOperationForTest(
        LogicalProductionDemand demand,
        OperationNode operation,
        string batchDraftKey,
        List<int> eligibleResources,
        DateTime earliestStart,
        ConstraintContext constraints,
        Dictionary<int, List<TimeWindow>> resourceOccupancy,
        DateTime planningEnd,
        int splitAlternatives,
        decimal minBatchQty)
        => TrySplitOperation(demand, operation, batchDraftKey, eligibleResources, earliestStart,
            constraints, resourceOccupancy, planningEnd, splitAlternatives, minBatchQty);

    /// <summary>
    /// 第4轮Split修复：尝试将工序拆分成多个小批次
    /// 文档§十三 13.3第6项：有限Split，Guardrail参数Split候选≤3
    /// </summary>
    private List<FinalTaskDraft> TrySplitOperation(
        LogicalProductionDemand demand,
        OperationNode operation,
        string batchDraftKey,
        List<int> eligibleResources,
        DateTime earliestStart,
        ConstraintContext constraints,
        Dictionary<int, List<TimeWindow>> resourceOccupancy,
        DateTime planningEnd,
        int splitAlternatives,
        decimal minBatchQty)
    {
        var splitTasks = new List<FinalTaskDraft>();

        // Guardrail：Split候选上限（P1-02：读冻结 SplitAlternatives，默认 3 → 尝试 2 分 / 3 分）
        // 拆分下限（P1-02：读冻结 MinBatchQty，默认 0.1）
        var splitCandidates = Enumerable.Range(2, Math.Max(0, splitAlternatives - 1)).ToArray();

        // ── 0号位 v1.1 §四 P0-02（2026-11-21）：**先算逐份净量与投入，再选槽** ──
        //   旧实现先用均分 `qtyPerSplit = PlannedProcessQty / splitCount` 算工时，而净量却是
        //   「整除+余数」的**不等整数批**（5 拆 2 份 = 2+3）⇒ 3 件批与 2 件批占**同样长度的窗口**
        //   ⇒ 资源分钟与实产量失配。改为逐份先定 `net → 投入(按 net 比例) → 工时`，再逐份选槽。
        var pieces = new List<(decimal Net, decimal Proc)>();
        var totalNetForSplit = demand.NetOutputQty == decimal.Truncate(demand.NetOutputQty)
            ? decimal.Truncate(demand.NetOutputQty)
            : decimal.Ceiling(demand.NetOutputQty);

        foreach (var splitCount in splitCandidates)
        {
            pieces.Clear();
            var piecesValid = true;
            for (int pi = 0; pi < splitCount; pi++)
            {
                decimal pieceNet;
                if (!demand.IsContinuation && demand.NetOutputQty > 0m)
                {
                    var baseNet = decimal.Floor(totalNetForSplit / splitCount);
                    var netRemainder = totalNetForSplit - baseNet * splitCount;
                    pieceNet = baseNet + ((decimal)pi < netRemainder ? 1m : 0m);
                    if (pieceNet <= 0m) { piecesValid = false; break; }   // 份数多于可整数分配的数量
                }
                else
                {
                    pieceNet = demand.NetOutputQty / splitCount;
                }

                var pieceProc = demand.NetOutputQty > 0m && totalNetForSplit > 0m
                    ? demand.PlannedProcessQty * pieceNet / totalNetForSplit
                    : demand.PlannedProcessQty / splitCount;
                if (pieceProc < minBatchQty) { piecesValid = false; break; }
                pieces.Add((pieceNet, pieceProc));
            }
            if (!piecesValid) continue;

            var candidateTasks = new List<FinalTaskDraft>();
            var candidateStart = earliestStart;
            bool allSplitsScheduled = true;

            // 尝试为每个Split找到时间槽
            for (int i = 0; i < splitCount; i++)
            {
                FinalTaskDraft? splitTask = null;

                // 遍历合格资源
                foreach (var resourceId in eligibleResources)
                {
                    // 计算Split Task的Duration
                    // 第5轮修复：CapacityFactor缺失或非法时跳过该资源
                    var capacityFactor = GetCapacityFactor(demand.MaterialId, operation, resourceId, constraints);
                    if (capacityFactor == null || capacityFactor <= 0)
                    {
                        continue; // CapacityFactor缺失/非法，跳过该资源
                    }
                    // P0-02：用**本份自己的投入量**算工时（不是均分），保证 2 件批 / 3 件批窗口不等长。
                    var adjustedDuration = operation.StandardDuration * pieces[i].Proc / capacityFactor.Value;
                    var processDuration = TimeSpan.FromMinutes((double)adjustedDuration);

                    // item1 接线（阶段二）：拆分件 Setup 走规则查找——首件前产品 = 资源时间线邻接；
                    // 后续件前产品 = 前一拆分件（同产品 → v1.2 §六 A→A 显式规则或 0）。
                    // 拆分件为模拟放置（成功前不入真实时间线/占用，成功后由调用方统一登记）；
                    // 固定前产品下解析值不随槽位变化，有界收敛（≤3 轮，实际 ≤2）。
                    int? fromMaterial = i == 0
                        ? constraints.ProductTimeline.GetPrevMaterial(resourceId, candidateStart)
                        : demand.MaterialId;
                    decimal setupMinutes = 0m;
                    TimeWindow? pieceSlot = null;
                    SetupOptimizer.SetupResolution? convergedResolution = null;   // SetupSource 填充：记录收敛解析结果
                    for (int iter = 0; iter < 3; iter++)
                    {
                        var totalDuration = processDuration + TimeSpan.FromMinutes((double)setupMinutes);
                        var slot = FindForwardSlot(
                            candidateStart,
                            totalDuration,
                            resourceId,
                            constraints,
                            resourceOccupancy,
                            planningEnd);
                        if (!slot.HasValue)
                        {
                            pieceSlot = null;
                            break;
                        }

                        var resolved = SetupOptimizer.ResolveSetupCore(
                            operation.OperationCode, operation.ProductionDepartmentId, operation.StageCode,
                            resourceId, fromMaterial, demand.MaterialId,
                            constraints.SetupExactRules, constraints.SetupDefaultRules);
                        if (resolved.SetupMinutes == setupMinutes)
                        {
                            pieceSlot = slot;
                            convergedResolution = resolved;   // SetupSource 填充：收敛值即实际命中类型
                            break;
                        }
                        setupMinutes = resolved.SetupMinutes;
                    }

                    if (pieceSlot.HasValue)
                    {
                        // 创建Split Task：Quantity按比例拆分
                        // Task的PlannedStartTime是加工开始时间（Setup之后）
                        var taskStart = pieceSlot.Value.Start + TimeSpan.FromMinutes((double)setupMinutes);
                        // 净量与投入量已在循环外按「整除+余数 / 按 net 比例」算好（P0-02），此处直接取本份值，
                        //   不再用均分 —— 否则工时（均分）与数量（不等整数批）互相矛盾。
                        var splitQuantity = pieces[i].Net;
                        var splitProcQty = pieces[i].Proc;
                        var splitSetupSource = convergedResolution.HasValue
                            ? SetupOptimizer.SetupOutcomeToSource(convergedResolution.Value.Outcome)
                            : null;
                        splitTask = CreateSplitTask(demand, operation, resourceId, taskStart, pieceSlot.Value.End, adjustedDuration, splitProcQty, splitQuantity, setupMinutes, constraints, batchDraftKey, splitSetupSource);

                        candidateTasks.Add(splitTask);

                        // 临时占用该槽（模拟，不真正修改resourceOccupancy）
                        candidateStart = pieceSlot.Value.End; // 下一个Split从当前结束时间开始
                        break;
                    }
                }

                if (splitTask == null)
                {
                    // 某个Split无法调度，该splitCount方案失败
                    allSplitsScheduled = false;
                    break;
                }
            }

            // 如果所有Split都成功调度，返回该方案
            if (allSplitsScheduled && candidateTasks.Count == splitCount)
            {
                return candidateTasks;
            }
        }

        // 所有Split方案都失败
        return new List<FinalTaskDraft>();
    }

    /// <summary>
    /// 第4轮Split修复：创建Split子任务
    /// </summary>
    private FinalTaskDraft CreateSplitTask(
        LogicalProductionDemand demand,
        OperationNode operation,
        int resourceId,
        DateTime start,
        DateTime end,
        decimal effectiveProcessMinutes,  // Duration-1：按**拆后**数量算的有效加工分钟（`StandardDuration × qtyPerSplit ÷ CapacityFactor`）
        decimal plannedProcessQty,
        decimal quantity,
        decimal setupMinutes,     // item1 接线（阶段二）：规则解析出的换型分钟
        ConstraintContext constraints,
        string batchDraftKey,     // P0-03：**本批真实归批键**（拆分是**批内**有限拆分 ⇒ 与本批同键）
        string? setupSource = null)  // SetupSource 填充（v1.2/5号位 值契约）：SetupOutcome → 大写 5 值
    {
        // P0-16修复：V1新生成的都是生产Task，统一使用PRODUCTION
        string taskType = "PRODUCTION";

        return new FinalTaskDraft
        {
            FinalDraftId = Guid.NewGuid().ToString(),
            SourceDraftId = demand.LogicalDemandKey,
            MaterialId = demand.MaterialId,
            FactoryId = demand.FactoryId,
            StageCode = operation.StageCode ?? string.Empty,
            OperationCode = operation.OperationCode,
            TaskType = taskType,
            ResourceId = resourceId,
            ResourceCode = GetResourceCode(resourceId, constraints),
            RouteCode = operation.RouteCode,
            PathId = operation.PathId,
            Quantity = quantity, // Split后的净产出
            PlannedProcessQty = plannedProcessQty, // Split后的加工数量
            UOM = demand.UOM ?? string.Empty,
            PlannedStartTime = start,
            PlannedEndTime = end,
            // Duration-1（拆批）：乘数＝本件拆后数量 `qtyPerSplit`（已写进上一行 PlannedProcessQty），
            //   与调用方 `adjustedDuration = StandardDuration × qtyPerSplit ÷ CapacityFactor` 同源
            EffectiveProcessMinutes = effectiveProcessMinutes,
            SetupTime = setupMinutes,   // item1 接线：规则值（RoutingOperation.SetupTime 已废止，v1.2 §1.2）
            SetupSource = setupSource,  // SetupSource 填充：SetupOutcome → 大写 5 值（2号位 原样落库）
            Priority = demand.DemandSequence,
            IsVirtual = false,
            // v1.6 §1：FinalTask 必须原样回传 ContinuationKey + 归批键（局部修复/拆分新建的 Task 同样要带）。
            // P0-02：批键**不由 Route/Path 派生**（键域 = (需求键, 批序号)）——
            //   重建的 Task 属**同一执行批**，必须复用 Phase2 为该批发出的键（否则同一批被劈成两个键）。
            ContinuationKey = demand.ContinuationKey,
            // P0-03：批内有限拆分**保持本批键**（拆分不产生新执行批）。
            ExecutionBatchDraftKey = batchDraftKey
        };
    }
}

/// <summary>
/// 修复结果（Phase 4 输出）
/// </summary>
internal class RepairResult
{
    public List<FinalTaskDraft> RepairedTasks { get; set; } = new();
    public List<string> StillUnscheduledKeys { get; set; } = new();
}

/// <summary>
/// 任务快照：用于Candidate传播检测真实变化
/// </summary>
internal class TaskSnapshot
{
    public int? ResourceId { get; set; }   // 非资源工序 Task（UNCONSTRAINED/WAIT_ONLY）为 NULL
    public DateTime PlannedStartTime { get; set; }
    public DateTime PlannedEndTime { get; set; }
    public decimal Quantity { get; set; }
}

/// <summary>
/// **2026-11-16｜Phase4 同资源重叠取证探针（1号位，只读、一次问清）**。
///
/// <para><b>为什么要它</b>：PV 999507 固定输入重放实测 —— `AFTER_PHASE2` 目标资源 0 重叠，
/// `AFTER_PHASE4` 同一资源出现 1 处重叠（45 分钟 Task 与 7.17 分钟 Task 相交），
/// Phase5 压实前后完全不变 ⇒ 重叠是 **Phase4 造出来的**。前一轮怀疑「裸 `.Add()` 破坏有序」，
/// 但 `FindForwardSlot` 本就有 `IsAscendingByStart` 自检并**原地重排**，该机理不成立。</para>
///
/// <para><b>一次问清的四件事</b>：
/// ① `OVERLAP` —— 第一条重叠出现在**哪个修复单元**（带 demandKey／批键），两条 Task 各是什么、是不是 Phase2 原有；
/// ② `UNREGISTERED` —— Task 放出去了、占用窗却没登记（后续 Task 根本看不见它）；
/// ③ `DUPKEY` —— 同一需求同一工序出现两个 Task（重复排产）；
/// ④ `ENTRY/EXIT/MOVED` —— 目标资源全部 Task 的入口／出口快照，谁被挪动、挪到哪。</para>
///
/// <para><b>零行为变化</b>：仅当 `APS_P4_OVERLAP_DIAG=1` 时工作，不设时所有方法第一行返回。
/// 目标资源由 `APS_P4_DIAG_RES` 指定（默认 1000025577），输出由 `APS_P4_DIAG_OUT` 指定文件
/// （同时打 stderr）；入口／出口快照写到 `<Out>.entry` / `<Out>.exit`。
/// 不写任何业务结果、不新增字段、不改判定。</para>
/// </summary>
internal static class PhaseFourOverlapDiag
{
    private static readonly bool Enabled =
        Environment.GetEnvironmentVariable("APS_P4_OVERLAP_DIAG") == "1";

    private static readonly int TargetRes =
        int.TryParse(Environment.GetEnvironmentVariable("APS_P4_DIAG_RES"), out var r) && r != 0
            ? r
            : 1000025577;

    private static readonly string? OutPath =
        Environment.GetEnvironmentVariable("APS_P4_DIAG_OUT");

    private static readonly HashSet<string> Reported = new(StringComparer.Ordinal);
    private static readonly object Gate = new();
    private static List<FinalTaskDraft>? _phase2Tasks;
    private static Dictionary<string, (DateTime OccStart, DateTime End)>? _entryWindows;
    private static int _checks;

    internal static void CaptureEntry(IReadOnlyList<FinalTaskDraft>? scheduled)
    {
        if (!Enabled) return;

        _phase2Tasks = new List<FinalTaskDraft>();
        _entryWindows = new Dictionary<string, (DateTime OccStart, DateTime End)>(StringComparer.Ordinal);
        var rows = new List<string> { "FinalDraftId|SourceDraftId|Stage|Op|Setup|OccStart|End" };

        if (scheduled is not null)
        {
            foreach (var t in scheduled)
            {
                if (t is null) continue;
                _phase2Tasks.Add(t);
                if (t.ResourceId != TargetRes) continue;
                var occ = t.PlannedStartTime.AddMinutes(-(double)t.SetupTime);
                _entryWindows[t.FinalDraftId ?? string.Empty] = (occ, t.PlannedEndTime);
                rows.Add(Row(t));
            }
        }

        WriteSide(".entry", rows);
        Report($"[P4DIAG] ENTRY scheduled={_phase2Tasks.Count} targetRes={TargetRes} entryRows={rows.Count - 1}");
    }

    /// <summary>扫目标资源占用窗：先报「未登记」，再报第一条重叠。同一条只报一次。</summary>
    internal static void Check(
        string tag,
        Dictionary<int, List<TimeWindow>>? occupancy,
        IReadOnlyList<FinalTaskDraft>? extraTasks,
        string? context)
    {
        if (!Enabled) return;
        _checks++;
        if (occupancy is null || !occupancy.TryGetValue(TargetRes, out var windows) || windows.Count < 2) return;

        var sorted = new List<TimeWindow>(windows);
        sorted.Sort(static (a, b) => a.Start.CompareTo(b.Start));

        // ① 「已放置但未登记」：Task 在结果里、窗口却不在占用表 ⇒ 后续 Task 根本看不见它。
        if (extraTasks is not null)
        {
            foreach (var t in extraTasks)
            {
                if (t is null || t.ResourceId != TargetRes) continue;
                var ws = t.PlannedStartTime.AddMinutes(-(double)t.SetupTime);
                var found = false;
                for (var i = 0; i < windows.Count; i++)
                {
                    if (windows[i].Start == ws && windows[i].End == t.PlannedEndTime) { found = true; break; }
                }

                if (found) continue;
                if (Reported.Add("UNREG|" + t.FinalDraftId))
                {
                    Report($"[P4DIAG] UNREGISTERED tag={tag} ctx={context} task={Describe(t)} occStart={ws:O} end={t.PlannedEndTime:O}");
                }

                break;
            }
        }

        // ② 第一条重叠（登记了但相交）
        for (var i = 1; i < sorted.Count; i++)
        {
            var prev = sorted[i - 1];
            var cur = sorted[i];
            if (cur.Start >= prev.End) continue;

            var key = $"{prev.Start:O}|{prev.End:O}|{cur.Start:O}|{cur.End:O}";
            if (!Reported.Add(key)) return;

            Report($"[P4DIAG] OVERLAP tag={tag} checks={_checks} ctx={context} windows={windows.Count}" +
                   $"\n         A {Resolve(prev)}" +
                   $"\n         B {Resolve(cur)}");
            return;
        }
    }

    /// <summary>Phase4 出口：全扫 + 重复键 + 挪动清单 + 出口快照。</summary>
    internal static void DumpExit(
        string tag,
        IReadOnlyList<FinalTaskDraft>? scheduled,
        IReadOnlyList<FinalTaskDraft>? repaired)
    {
        if (!Enabled) return;

        var all = new List<FinalTaskDraft>();
        if (scheduled is not null) foreach (var t in scheduled) if (t is not null) all.Add(t);
        if (repaired is not null) foreach (var t in repaired) if (t is not null) all.Add(t);

        Check(tag, BuildOcc(all), null, "exit");

        // ③ 重复键：同一需求同一工序出现两个 Task
        var seen = new Dictionary<string, FinalTaskDraft>(StringComparer.Ordinal);
        var dup = 0;
        foreach (var t in all)
        {
            var k = $"{t.SourceDraftId}|{t.StageCode}|{t.OperationCode}";
            if (seen.TryAdd(k, t)) continue;
            dup++;
            if (dup <= 5)
            {
                var p0 = seen[k];
                Report($"[P4DIAG] DUPKEY {k}\n         A {Describe(p0)}\n         B {Describe(t)}");
            }
        }

        // ④ 出口快照 + 挪动清单
        var rows = new List<string> { "FinalDraftId|SourceDraftId|Stage|Op|Setup|OccStart|End" };
        var moved = 0;
        foreach (var t in all)
        {
            if (t.ResourceId != TargetRes) continue;
            rows.Add(Row(t));
            var occ = t.PlannedStartTime.AddMinutes(-(double)t.SetupTime);
            if (_entryWindows is not null
                && _entryWindows.TryGetValue(t.FinalDraftId ?? string.Empty, out var e)
                && (e.OccStart != occ || e.End != t.PlannedEndTime))
            {
                moved++;
                if (moved <= 40)
                {
                    Report($"[P4DIAG] MOVED {Describe(t)} from {e.OccStart:O}..{e.End:O} to {occ:O}..{t.PlannedEndTime:O}");
                }
            }
        }

        WriteSide(".exit", rows);
        Report($"[P4DIAG] EXIT tag={tag} dupKeys={dup} moved={moved} scheduled={scheduled?.Count ?? 0} repaired={repaired?.Count ?? 0} exitRows={rows.Count - 1}");
    }

    private static Dictionary<int, List<TimeWindow>> BuildOcc(List<FinalTaskDraft> all)
    {
        var occ = new Dictionary<int, List<TimeWindow>>();
        foreach (var t in all)
        {
            if (t.ResourceId is not int rid) continue;
            if (!occ.TryGetValue(rid, out var list)) { list = new List<TimeWindow>(); occ[rid] = list; }
            list.Add(new TimeWindow(t.PlannedStartTime.AddMinutes(-(double)t.SetupTime), t.PlannedEndTime));
        }

        return occ;
    }

    private static string Row(FinalTaskDraft t)
        => $"{t.FinalDraftId}|{t.SourceDraftId}|{t.StageCode}|{t.OperationCode}|{t.SetupTime}|" +
           $"{t.PlannedStartTime.AddMinutes(-(double)t.SetupTime):O}|{t.PlannedEndTime:O}";

    private static string Describe(FinalTaskDraft t)
    {
        var inPhase2 = _phase2Tasks is not null && _phase2Tasks.Exists(x => x.FinalDraftId == t.FinalDraftId);
        return $"[{t.FinalDraftId} src={t.SourceDraftId} {t.StageCode}/{t.OperationCode} qty={t.Quantity} " +
               $"setup={t.SetupTime} occ={t.PlannedStartTime.AddMinutes(-(double)t.SetupTime):O}..{t.PlannedEndTime:O} " +
               $"inPhase2={inPhase2}]";
    }

    private static string Resolve(TimeWindow w)
    {
        if (_phase2Tasks is not null)
        {
            foreach (var t in _phase2Tasks)
            {
                if (t.ResourceId != TargetRes) continue;
                if (t.PlannedEndTime == w.End && t.PlannedStartTime.AddMinutes(-(double)t.SetupTime) == w.Start)
                    return Describe(t);
            }
        }

        return $"[未在 Phase2 快照中找到] {w.Start:O}..{w.End:O}";
    }

    private static void WriteSide(string suffix, List<string> rows)
    {
        if (string.IsNullOrEmpty(OutPath)) return;
        try
        {
            File.WriteAllLines(OutPath + suffix, rows);
        }
        catch
        {
            // 诊断写盘失败不得影响求解
        }
    }

    private static void Report(string line)
    {
        lock (Gate)
        {
            try
            {
                if (!string.IsNullOrEmpty(OutPath))
                {
                    File.AppendAllText(OutPath, line + Environment.NewLine);
                }
            }
            catch
            {
                // 诊断写盘失败不得影响求解
            }

            Console.Error.WriteLine(line);
        }
    }
}