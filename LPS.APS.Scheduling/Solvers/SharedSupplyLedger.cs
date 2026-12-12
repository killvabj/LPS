using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;

namespace LPS.APS.Scheduling.Solvers;

/// <summary>一条**共享供给事件**（库存/在途等非 Task 供给，或我方一个物理批的完工）。</summary>
internal readonly record struct SupplyEvent(DateTime At, decimal Qty, string SourceId);

/// <summary>一个父件的必要量需求（父边 `RequiredQty` + 适用 LT）。</summary>
internal readonly record struct ParentNeed(string ParentKey, decimal RequiredQty, decimal LagMinutes);

/// <summary>台账一行：某时点累计供给，以及该时点已齐套的父件。</summary>
internal readonly record struct SupplyLedgerRow(DateTime At, decimal CumulativeSupply, IReadOnlyList<string> ReadyParents);

/// <summary>
/// **一次检查真正选中的来源份额**（0号位 v2.23 §2.1）。
///
/// <para>旧实现只把「该子件共需多少」带出 <c>TryComputeEdgeFloors</c>，提交时再用
/// `AllocateRange(timeline, 已消费总量, take)` 按 FIFO **重新推**来源 ⇒ 检查说「A 占 S1 40」、
/// 提交却落成「A 占 S1 20 + S2 20」。本结构把检查选中的 `(子件, 来源, 量)` 原样带出，
/// 让提交点提交**同一份预留**，不得重算。</para>
///
/// <para>不新增公共 DTO：`internal` 结构，只在 Solver 内部流转。</para>
/// </summary>
internal readonly record struct SupplyReservation(string ChildKey, string SourceId, decimal Qty);

/// <summary>
/// **共享供给的逐父顺序消费台账**（0号位 v2.16 §3，对应两张验收图）。
///
/// <para><b>规则</b>：同一子需求的合法供给（库存 + 在途 + 我方物理批完工）按时间合并成一条时间表；
/// 父件按**既定顺序**依次消费：第 i 个父件的齐套时点 =
/// 累计供给首次 ≥ 「前 i 个父件必要量之和」的时点，再加该父件的适用 LT。</para>
///
/// <para><b>不算数的东西</b>：</para>
/// <list type="bullet">
///   <item>非 Task 供给若时间未知（`AvailableTime=null` 且不是库存）⇒ **不入账**，不当作即期可用；</item>
///   <item>同一物理批多道 OP 只算一次（批量取该批最大 `Quantity`，时点取最晚完工）；</item>
///   <item>多 Stage 时不重复发放：调用方传 <c>requiredStageCode</c> 只取该 Stage 的批。</item>
/// </list>
///
/// <para>计划消费 ≠ 实际领用；结果只作计划下界，必须标明计算依据。</para>
/// </summary>
internal static class SharedSupplyLedger
{
    /// <summary>
    /// 供给事实的**已知程度**（0号位 v2.22 §2.2）：
    /// 用来区分「明确合法可用量 0」与「没有任何供给事实 / 时间未知」——
    /// 前者必须 <c>UNREACHED</c>（不得当作可执行供给），后者只能 <c>UNKNOWN</c>（不可判）。
    /// </summary>
    internal enum SupplyFactKind
    {
        /// <summary>台账里没有任何该子件的供给事实（合法 LT-only / 未装载）。</summary>
        None = 0,

        /// <summary>有供给行，但合法可用量为 0（显式 0 行、已耗尽等）。</summary>
        KnownZero = 1,

        /// <summary>有正量供给行，但可用时间未知且不是库存 ⇒ 不可当作即期可用。</summary>
        UnknownTime = 2,

        /// <summary>至少有一笔可入账的正量供给。</summary>
        Usable = 3,

        /// <summary>
        /// **非法输入**：出现负数量行（0号位 v2.23 §2.4：负数不是合法零）。
        /// 既不能当「已完成」，也不能当「确定不足」——按不可判处理，并如实留痕。
        /// </summary>
        InvalidNegative = 4
    }

    /// <summary>
    /// 按**同一份输入**判定某子件的供给事实类别（不读库、不猜）。
    /// 与 <see cref="BuildTimelineForDemand"/> 使用同一匹配口径（原始 `DemandKey`）。
    /// </summary>
    internal static SupplyFactKind ClassifySupplyFacts(
        DomainSolveRequest request,
        IEnumerable<FinalTaskDraft>? scheduledTasks,
        string childDemandKey,
        // 2026-12-09（独立审查 LOW）：分类内部的 timeline 必须与判定路径**同一份**。
        //   此前没传 constraints ⇒ 缺「必要 Stage 无工序 ⇒ 前段产出 + 适用 LT」那批事件，
        //   可能出现「下界闸门看到有供给、分类却说 None」的分叉。两个调用方（P2/P4）都已持有 constraints。
        ConstraintContext? constraints = null)
    {
        var lpd = request.LogicalProductionDemands
            .FirstOrDefault(d => string.Equals(d.LogicalDemandKey, childDemandKey, StringComparison.Ordinal));

        var hasZero = false;
        var hasUnknownTime = false;
        var hasNegative = false;

        if (lpd is not null && !string.IsNullOrEmpty(lpd.DemandKey))
        {
            foreach (var row in request.AllocationLineage ?? Array.Empty<AllocationLineage>())
            {
                if (row is null) continue;
                if (!string.Equals(row.DemandKey, lpd.DemandKey, StringComparison.Ordinal)) continue;

                // 0号位 v2.23 §2.4：**负数属非法输入**，不是合法零；按不可判处理并让调用方留痕。
                if (row.Quantity < 0m)
                {
                    hasNegative = true;
                    continue;
                }

                if (row.Quantity == 0m)
                {
                    hasZero = true;
                    continue;
                }

                // 与 `BuildTimeline` 同一判据：**有时间，或库存**，才真正入账；
                //   正量但时间未知的非库存 ⇒ 不入账 ⇒ 只能算「不可判」，不能冒充确定可用。
                if (row.AvailableTime is null
                    && !string.Equals(row.SupplyType, "INVENTORY", StringComparison.OrdinalIgnoreCase))
                {
                    hasUnknownTime = true;
                }
            }
        }

        // 0号位 v2.23 §2.4：分类必须与 `BuildTimeline` 使用**同一份已校验事件集合** ——
        //   所以直接看真实 timeline（含 Stage 作用域、批内取最大、时间未知不入账等全部规则），
        //   不再用「任意 SourceDraftId 相同的 Task 即 Usable」这种粗判。
        if (hasNegative) return SupplyFactKind.InvalidNegative;

        var timeline = BuildTimelineForDemand(request, scheduledTasks, childDemandKey, constraints);
        if (timeline.Any(e => e.Qty > 0m)) return SupplyFactKind.Usable;

        if (hasUnknownTime) return SupplyFactKind.UnknownTime;
        return hasZero ? SupplyFactKind.KnownZero : SupplyFactKind.None;
    }

    /// <summary>
    /// 合并供给时间表：非 Task 供给（库存等）＋ 我方物理批完工。
    /// </summary>
    /// <param name="nonTaskSupplies">(数量, 可用时间, 供给类型, 来源标识)；`INVENTORY` 且时间为空 ⇒ 计划起点可用。</param>
    /// <param name="childTasks">该子需求已落 Task。</param>
    /// <param name="planningStart">计划起点（库存的默认可用时点）。</param>
    /// <param name="requiredStageCode">必要的 Stage；提供时只取该 Stage 的 Task，避免跨 Stage 重复发放。</param>
    internal static List<SupplyEvent> BuildTimeline(
        IEnumerable<(decimal Quantity, DateTime? AvailableAt, string? SupplyType, string SourceId)>? nonTaskSupplies,
        IEnumerable<FinalTaskDraft>? childTasks,
        DateTime planningStart,
        string? requiredStageCode = null,
        // 0号位 v2.28 §一（甲）：必要 Stage 无工序时，用「前段产出 + 该段适用 LT（按 WORK 推进）」
        //   作为**必要 Stage 完成证据**。不传这三项 ⇒ 行为与改前逐字一致（缺省 = 旧口径）。
        DomainSolveRequest? request = null,
        LogicalProductionDemand? lpd = null,
        ConstraintContext? constraints = null)
    {
        var events = new List<SupplyEvent>();

        foreach (var s in nonTaskSupplies ?? Enumerable.Empty<(decimal, DateTime?, string?, string)>())
        {
            if (s.Quantity <= 0m) continue;

            // ── 0号位 v2.29 §2.1：`NEW_REQUIREMENT` 是**需求自身生产占位**（`AvailableAt = DueDate`），
            //   不是真实物料供给 ⇒ **不得作为可消费供给入账**。
            //   ① 与真实产出叠加 ⇒「自制 14@12-10」+「真实落定 14@T1」= 事件 28，真实只有 14；
            //   ② 需用日会被当成「料在 12-10 到」⇒ **未知 LT 也能靠需用日变成可消费时间**。
            //   保留 DTO 与 Pegging 原分配/血缘（不删、不改 DueDate），只是 Solver 侧不当供给。
            //   剔除后该边若**无任何可用事件** ⇒ 按主账 v1.47 `:141` ②「供给时间未知 ⇒ 不可判/未闭合」，
            //   不是「已知不足」（不是 U），也不得据此报越序。
            if (string.Equals(s.SupplyType, "NEW_REQUIREMENT", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            DateTime at;
            if (s.AvailableAt is { } known)
            {
                at = known;
            }
            else if (string.Equals(s.SupplyType, "INVENTORY", StringComparison.OrdinalIgnoreCase))
            {
                // 库存：已在库 ⇒ 计划起点可用（图上「当前 30」）。
                at = planningStart;
            }
            else
            {
                // 时间未知的非库存供给：不当作即期可用（0号位：「未知不作即期」）。
                continue;
            }

            events.Add(new SupplyEvent(at, s.Quantity, s.SourceId));
        }

        if (childTasks is not null)
        {
            var taskList = childTasks.Where(t => t is not null).ToList();
            var hasRequiredStageTasks = !string.IsNullOrEmpty(requiredStageCode)
                && taskList.Any(t => string.Equals(t.StageCode, requiredStageCode, StringComparison.Ordinal));

            // ── 0号位 v2.28 §一（甲，2026-12-09）：必要 Stage 无工序 ⇒ 用前段产出 + 该段适用 LT ──
            //   旧行为：`scoped` 按 requiredStageCode 过滤后为空 ⇒ **一条 TASK 事件都不产**
            //     ⇒ 该子件的真实产出被整条抹掉，台账只能看到非 Task 供给（PV999726 的形态）。
            //   甲：保留该 Stage 作为**必经段**（不改 RequiredStage、不回落别的段），
            //     以「前段产出完工 + 该段适用 LT（按 WORK 窗口推进）」作为**必要 Stage 完成证据**。
            //     ⚠ 缺真实 LT / WORK 窗口证明不了 ⇒ **不产事件**（0号位：不得作可消费时间）。
            //     ⚠ 只有调用方显式传入 request/lpd/constraints 才启用；否则行为与改前逐字一致。
            var useLeadTimeFallback = !string.IsNullOrEmpty(requiredStageCode)
                                      && !hasRequiredStageTasks
                                      && request is not null
                                      && lpd is not null
                                      && constraints is not null;

            var scoped = string.IsNullOrEmpty(requiredStageCode) || hasRequiredStageTasks
                ? taskList.Where(t => string.IsNullOrEmpty(requiredStageCode)
                                      || string.Equals(t.StageCode, requiredStageCode, StringComparison.Ordinal))
                : (useLeadTimeFallback
                    ? taskList
                    : Enumerable.Empty<FinalTaskDraft>());

            foreach (var batch in scoped
                         .Where(t => t is not null)
                         .GroupBy(
                             // ── 2026-12-09 修正（独立审查 HIGH）：fallback 分支不能按 per-Stage 键分组 ──
                             //   fallback 会把**全部 Stage** 的 Task 都放进 `scoped`；
                             //   `StageExecutionBatchDraftKey` 是 `StageExecutionBatchKey(EB, StageCode)`
                             //   （`PhaseTwoInitialScheduler.cs:7999`，注释明写「Stage 内 MES 执行批身份，
                             //   **不是**跨 Stage 链键」）⇒ 同一物理批在 BJ_MACH / BJ_SURF 各成一簇，
                             //   **每个上游 Stage 各发一笔**，供给按 Stage 数成倍放大（可导致父件假通过）。
                             //   ⇒ 此时按**跨 Stage 物理批** `ExecutionBatchDraftKey` 合并：一批只发一笔，
                             //     量取各 OP 瓶颈、时点取最晚完工（与本方法既有语义一致）。
                             //   非 fallback 分支仍用 per-Stage 键（那里只取必要 Stage 的 Task，语义正确）。
                             t => useLeadTimeFallback
                                 ? (string.IsNullOrEmpty(t.ExecutionBatchDraftKey)
                                     ? "#" + t.FinalDraftId
                                     : t.ExecutionBatchDraftKey)
                                 : (K06BatchLedger.StageBatchKeyOf(t) ?? ("#" + t.FinalDraftId)),
                             StringComparer.Ordinal))
            {
                // ── 0号位 v2.28 §二（2026-12-09 批准）：**部分 Task 不得冒充完整净产出** ──
                //   旧写法 `Max(t => t.Quantity)` 有两个错：
                //     ① 同一 OP 被合法拆成两片（4+6）时只取 6 ⇒ 把「已做完 10」说成「只做了 6」；
                //     ② 多 OP 的批里取最大 ⇒ 若首道投入 100、末道净产出 60，会把 100 当成可供量。
                //   现口径（0号位 v2.28 §二逐字）：「去除重复表示；**同 OP 合法独立片可累加**，
                //   不跨 OP/Stage 重复累计，**不盲取 max、sum、min**」，最小反例点名
                //   「**同 OP 合法 4+6 与重复记录**」。
                //   ⇒ 同 OP 内部**不能裸求和**（重复登记会放大，如 100,100 ⇒ 200）：
                //     按时间区间判「合法独立片 vs 同一物理片的重复表示」，见 `SumNonOverlappingPieces`。
                //   **跨 OP 取瓶颈（最小）** —— 一个批要算完成，每道 OP 都得做完，可供量只能取最小那道。
                //   ⚠ 已知边界：**整道必要 OP 缺失**时本函数看不出来（这里没有路由图），
                //     那属 §4.1 同一洞，不在此伪判。
                var qtyByOp = new Dictionary<string, decimal>(StringComparer.Ordinal);
                foreach (var opPieces in batch
                             .Where(t => t is not null)
                             .GroupBy(
                                 t => (t.StageCode ?? string.Empty) + "|" + (t.OperationCode ?? string.Empty),
                                 StringComparer.Ordinal))
                {
                    qtyByOp[opPieces.Key] = SumNonOverlappingPieces(opPieces);
                }

                var batchQty = decimal.MaxValue;
                foreach (var opQty in qtyByOp.Values)
                {
                    if (opQty < batchQty) batchQty = opQty;
                }
                if (batchQty == decimal.MaxValue) batchQty = 0m;

                // ── 0号位 v2.29 §2.2（2026-12-09）：**缺整道必要 OP 不得发事件** ──
                //   旧实现只对「观测到的 OP」取 min：必要 Stage 有 2 道必要 OP、只落 1 道，
                //   照样发一笔供给事件（原文点名的洞）。现按已选真实链核该 Stage 的**每一道 OP**。
                //   ⚠ 只在调用方传了 request/lpd/constraints 时启用（不传 ⇒ 与改前逐字一致）。
                if (!useLeadTimeFallback
                    && request is not null && lpd is not null && constraints is not null
                    && !string.IsNullOrEmpty(requiredStageCode))
                {
                    if (!TryProveRequiredStageOpsComplete(
                            lpd, constraints, batch.FirstOrDefault()?.ExecutionBatchDraftKey,
                            requiredStageCode, batch.ToList(), out var provedStageQty))
                    {
                        continue;
                    }
                    batchQty = provedStageQty;
                }

                // 本批的**完工时点** = 最晚那道工序的结束。
                //   ⚠ fallback 分支里这个「最晚完工」会被**必要链内**的最晚完工覆盖
                //     （见 `TryProveLeadTimeOnlyCompletion` 的 `provedAt`）—— 不认链外 Task 的时间。
                var at = batch.Max(t => t.PlannedEndTime);
                if (useLeadTimeFallback)
                {
                    // ── 0号位 v2.29 §2.2（2026-12-09）：纯 LT 段必须**逐条可证**才发事件 ──
                    //   旧实现只要「必要 Stage 无 Task」就启用 fallback：这**不能证明**
                    //   该段无 Routing、真实必要 Path、全部前序完成 ⇒ **缺整道必要 OP 也可能发事件**
                    //   （放大可用供给，父件假通过）。原文要求：
                    //   「按已选真实链、合法 time-only 身份、完整必要 OP/DAG、正确厂、匹配 LT 和 WORK
                    //     逐段完成……**不自动退回最后有 Task 或跨不相干 Stage/Path，不增 Supply**」。
                    //   ⇒ 任一条件证不出来就 continue（不产事件）—— 不猜、不靠「最后完工的那条 Task」。
                    if (!TryProveLeadTimeOnlyCompletion(
                            request!, lpd!, constraints!, batch.Key, requiredStageCode!, batch.ToList(),
                            out var provedQty, out var provedAt, out var fromStage,
                            out var tailHours, out var tailFact))
                    {
                        continue;
                    }

                    batchQty = provedQty;   // 只认**必要链上各 OP** 的瓶颈量（不夹带链外 Task）
                    at = provedAt;          // 只认**必要链上**的最晚完工（不认链外 Task 的时间）

                    RoutelessLeadTimePolicy.TryAdvance(
                        request, constraints!, lpd!, fromStage, requiredStageCode, at,
                        out var advancedAt, out var resolved, out var anyLegRegistered);

                    // ── 链尾兜底（0号位 v2.28 §一「甲」的必要补充）──────────────────
                    //   `BuildRoutelessLeadSteps` 对**链尾那段**（无 ToStageCode）**不登记**
                    //   （PhaseOneConstraintBuilder 循环末注释）。而本例的 `CN_SURF` 正是链尾必经段：
                    //   链 = BJ_MACH(10) → CN_SURF(20)，它在 routelessSet 里但后面没有 Routing 段
                    //   ⇒ 拿不到 leg ⇒ resolved=false ⇒ 若就此放弃，本例仍只会看到 12-10。
                    //   甲 的口径本来就是「以**真实 StageLeadTimeParam**、实际必要前序、适用 WORK 窗口」，
                    //   不依赖「是否登记成 leg」⇒ 这里直接按 (MaterialId, StageCode) 精确命中取 LT。
                    //
                    //   ⚠ `tailHours` / `tailFact` 由 `TryProveLeadTimeOnlyCompletion` 按
                    //     `StageTimingNodeBuilder.ResolveLeadTime` **同源**口径解析并已校验：
                    //     MISSING（含值域外脏层级）/ 负 LT / `IsLeadTimeOnly != true` ⇒ 那里就直接
                    //     continue 了，走不到这里 —— 不存在「把 72h 兜底当真实 LT」的路径。
                    //
                    //   ── 0号位 v2.29 §2.2（2026-12-09）：**不能掩盖中间缺段** ──
                    //     `resolved == false` 有两种原因，必须分开：
                    //       ① **整段没有任何 leg 登记**（链尾段本来就不登记）⇒ 才许用链尾参数兜底；
                    //       ② **有 leg、但某一片未解析/窗口不足**（中间缺段）⇒ 若还拿链尾参数兜底，
                    //          等于跳过中间那段等待时间 ⇒ 齐套时点**算早**。此时不产事件。
                    if (!anyLegRegistered)
                    {
                        // ── 0号位 v2.29 §2.2「**连续多个纯 LT**」──────────────────────────
                        //   旧实现只拿「必要 Stage 自己那一段」的 LT：链尾若连续两段以上
                        //   无 Routing（如 BJ_SURF → CN_SURF），中间那段等待被整段漏掉 ⇒ 算早。
                        //   现按 Phase1 以 `ToStageCode = 空` 登记的**链尾段**逐段推进；
                        //   没有这类登记（无工艺链数据）才退回单段口径（零回归）。
                        var trailingStatus = TryAdvanceTrailingRoutelessStages(
                            request, constraints!, lpd!, fromStage, requiredStageCode!, at,
                            out var trailingEnd);

                        if (trailingStatus == TrailingAdvance.Unprovable)
                        {
                            // 链尾段存在但证明不了（必要时点不在段内 / 某段缺 LT / 窗口不足）
                            //   ⇒ 不产事件，不用单段口径把它"补"回去。
                            continue;
                        }

                        if (trailingStatus == TrailingAdvance.Applied)
                        {
                            resolved = true;
                            advancedAt = trailingEnd;
                        }
                        else if (tailHours <= 0m)
                        {
                            // LT = 0 是合法命中值：时间确定，不需要 WORK 窗口。
                            resolved = true;
                            advancedAt = at;
                        }
                        else if (StageTimingNodeBuilder.TryAdvanceByWorkHours(
                                     request, lpd!, requiredStageCode!, at, tailHours,
                                     out var tailEnd, out _,
                                     // 链尾无工序段正是典型 time-only 段：必须传 `IsLeadTimeOnly`，
                                     //   它决定走「FACTORY_LEVEL 窗口」还是「查部门上下文再按 DEPARTMENT_LEVEL」
                                     //   （`StageTimingNodeBuilder.BuildCore:551-557` 同样传，两处必须一致）。
                                     isLeadTimeOnly: tailFact!.IsLeadTimeOnly,
                                     stageFactoryIdByDemandStage: constraints!.StageFactoryIdByDemandStage))
                        {
                            resolved = true;
                            advancedAt = tailEnd;
                        }
                    }

                    // 缺真实 LT / WORK 窗口不足 ⇒ **不产事件**（不得作可消费时间）。
                    if (!resolved) continue;
                    at = advancedAt;
                }

                events.Add(new SupplyEvent(
                    at,
                    batchQty,
                    "TASK:" + batch.Key));
            }
        }

        // 0号位 v2.19 §5（RulePriority/P-003 核证）：来源顺序必须按**合法序号数值**，
        //   不能按字符串——`LINEAGE:10` 字典序在 `LINEAGE:2` 之前，会把第 10 笔提前扣掉。
        return events
            .OrderBy(e => e.At)
            .ThenBy(e => SourceOrderKind(e.SourceId))
            .ThenBy(e => SourceOrderNumber(e.SourceId))
            .ThenBy(e => e.SourceId, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// 纯 LT 段（必要 Stage 无工序）的**完成可证性**（0号位 v2.29 §2.2）。
    ///
    /// <para>逐条核，缺一不可 —— 任一条证不出来就返回 <c>false</c>，调用方**不产事件**：</para>
    /// <list type="number">
    ///   <item><b>已选真实链</b>：能解析出本批（或本需求）选定的 Path 及其 `RoutingGraph`；
    ///         无图 / 空图 / 路径不可解析 ⇒ 证明不了必要 OP 与 DAG；</item>
    ///   <item><b>time-only 身份</b>：该 Path 在必要 Stage **没有任何工序**（有工序 = 真必要 OP 没排，
    ///         不得用 LT 冒充完成），且 LT 事实显式 `IsLeadTimeOnly = true`；</item>
    ///   <item><b>匹配 LT</b>：`ResolveLeadTime` 不得回落 MISSING、不得为负；</item>
    ///   <item><b>完整必要 OP</b>：链上**每一道**工序在本批都必须有落定 Task；同 OP 多笔按
    ///         <see cref="TrySumIndependentPieces"/> 可证（不可证 ⇒ 不放行）；</item>
    ///   <item><b>链尾身份</b>：DAG 汇点（无后继的工序）**唯一**；多个汇点 ⇒ 链尾不唯一，
    ///         不猜「最后有 Task 的那个 Stage」。</item>
    /// </list>
    ///
    /// <para>输出：<paramref name="batchQty"/> = 链上各 OP 的**瓶颈量**（取最小，按本批计划量封顶）；
    /// <paramref name="at"/> = 链上最晚完工；<paramref name="fromStage"/> = 汇点所在 Stage
    /// （LT 从它推进到必要 Stage）；<paramref name="tailHours"/>/<paramref name="tailFact"/> 供链尾兜底复用。</para>
    /// </summary>
    /// <summary>
    /// 解析**已选真实链**：本批 → 本需求 → 需求自述 `(RouteCode, PathId)`，取对应 `RoutingGraph`。
    /// 无图 / 空图 / 路径不可解析 ⇒ <c>null</c>（调用方按「证明不了 ⇒ 不发事件」处理）。
    /// </summary>
    private static (RoutingGraph Graph, IReadOnlyList<(OperationNodeKey Key, OperationNode Node)> Ops)?
        TryResolveChosenPath(LogicalProductionDemand lpd, ConstraintContext constraints, string? batchKey)
    {
        if (!constraints.RoutingGraphs.TryGetValue(lpd.MaterialId, out var byPath) || byPath.Count == 0)
        {
            return null;
        }

        RoutePathKey? path = null;
        if (!string.IsNullOrEmpty(batchKey)
            && constraints.ChosenBatchRoutePaths.TryGetValue(batchKey!, out var chosenBatchPath))
        {
            path = chosenBatchPath;
        }
        else if (!string.IsNullOrEmpty(lpd.LogicalDemandKey)
                 && constraints.ChosenRoutePaths.TryGetValue(lpd.LogicalDemandKey, out var chosenDemandPath))
        {
            path = chosenDemandPath;
        }
        else if (!string.IsNullOrEmpty(lpd.RouteCode) && lpd.PathId is int pathId)
        {
            path = RoutePathKey.Of(lpd.RouteCode!, pathId);
        }

        if (path is null || !byPath.TryGetValue(path.Value, out var graph) || graph is null)
        {
            return null;
        }

        var ops = new List<(OperationNodeKey Key, OperationNode Node)>();
        foreach (var pair in graph.Operations)
        {
            if (pair.Value is null || string.IsNullOrEmpty(pair.Value.OperationCode)) continue;
            ops.Add((pair.Key, pair.Value));
        }

        return ops.Count == 0 ? null : (graph, ops);
    }

    /// <summary>
    /// 非 fallback 路径（必要 Stage **有** Task）的**必要 OP 完整性**（0号位 v2.29 §2.2）。
    ///
    /// <para>旧实现只对「观测到的 OP」取 min：必要 Stage 有 2 道必要 OP、只落 1 道，
    /// 照样发一笔供给事件 —— 即原文点名的「**缺整道必要 OP 仍可能发事件**」。</para>
    ///
    /// <para>现按已选真实链核：图里该必要 Stage 的**每一道 OP** 都必须在本批落定
    /// （同 OP 多笔按 <see cref="TrySumIndependentPieces"/> 可证）；量取这些 OP 的瓶颈值。
    /// 无图 / 图里没有该 Stage 的工序 / 缺任一道 OP ⇒ 不产事件。</para>
    /// </summary>
    private static bool TryProveRequiredStageOpsComplete(
        LogicalProductionDemand lpd,
        ConstraintContext constraints,
        string? batchKey,
        string requiredStageCode,
        IReadOnlyList<FinalTaskDraft> batchTasks,
        out decimal batchQty)
    {
        batchQty = 0m;

        var resolvedPath = TryResolveChosenPath(lpd, constraints, batchKey);
        if (resolvedPath is null) return false;

        var requiredOps = new List<OperationNode>();
        foreach (var (_, node) in resolvedPath.Value.Ops)
        {
            if (string.Equals(node.StageCode, requiredStageCode, StringComparison.Ordinal))
            {
                requiredOps.Add(node);
            }
        }
        if (requiredOps.Count == 0) return false;   // 图里没有该必要 Stage 的工序 ⇒ 身份不自洽

        var minQty = decimal.MaxValue;
        foreach (var node in requiredOps)
        {
            var pieces = new List<FinalTaskDraft>();
            foreach (var task in batchTasks)
            {
                if (task is null) continue;
                if (!string.Equals(task.StageCode, node.StageCode, StringComparison.Ordinal)) continue;
                if (!string.Equals(task.OperationCode, node.OperationCode, StringComparison.Ordinal)) continue;
                pieces.Add(task);
            }

            if (pieces.Count == 0) return false;   // 缺整道必要 OP ⇒ 不得发事件
            if (!TrySumIndependentPieces(pieces, out var qty)) return false;

            if (lpd.NetOutputQty > 0m && qty > lpd.NetOutputQty) qty = lpd.NetOutputQty;
            if (qty < minQty) minQty = qty;
        }
        if (minQty == decimal.MaxValue) return false;

        batchQty = minQty;
        return true;
    }

    /// <summary>链尾「连续多个纯 LT」的推进结果。</summary>
    private enum TrailingAdvance
    {
        /// <summary>没有以 `ToStageCode = 空` 登记的链尾段 ⇒ 调用方按既有单段口径处理。</summary>
        NotRegistered,

        /// <summary>已按链尾段**逐段**推进到必要 Stage。</summary>
        Applied,

        /// <summary>链尾段存在但**证明不了** ⇒ 不产事件（不得退回单段口径把它补回去）。</summary>
        Unprovable
    }

    /// <summary>
    /// 按**链尾段**（Phase1 以 `ToStageCode = 空` 登记）从 <paramref name="fromStage"/> 起
    /// 逐段推进到必要 Stage（0号位 v2.29 §2.2「连续多个纯 LT」）。
    ///
    /// <para>每一段都必须：LT 已解析、非负；有 `IsLeadTimeOnly = true` 的事实；
    /// 按**该段自己的** WORK 窗口推进成功。任一段不满足 ⇒ <see cref="TrailingAdvance.Unprovable"/>。
    /// 必要 Stage 不在链尾段里 ⇒ 顺序不可证，同样 <see cref="TrailingAdvance.Unprovable"/>。</para>
    /// </summary>
    private static TrailingAdvance TryAdvanceTrailingRoutelessStages(
        DomainSolveRequest request,
        ConstraintContext constraints,
        LogicalProductionDemand lpd,
        string? fromStage,
        string requiredStageCode,
        DateTime cursor,
        out DateTime end)
    {
        end = cursor;
        if (string.IsNullOrEmpty(lpd.LogicalDemandKey)) return TrailingAdvance.NotRegistered;
        if (!constraints.RoutelessLeadStepsByDemand.TryGetValue(lpd.LogicalDemandKey, out var steps)
            || steps is null || steps.Count == 0)
        {
            return TrailingAdvance.NotRegistered;
        }

        IReadOnlyList<ConstraintContext.RoutelessLeadLeg>? run = null;
        foreach (var step in steps)
        {
            if (!string.IsNullOrEmpty(step.ToStageCode)) continue;   // 只认链尾段
            if (!string.Equals(step.FromStageCode, fromStage ?? string.Empty, StringComparison.Ordinal)) continue;
            run = step.Legs;
            break;
        }
        if (run is null || run.Count == 0) return TrailingAdvance.NotRegistered;

        var requiredIndex = -1;
        for (var i = 0; i < run.Count; i++)
        {
            if (string.Equals(run[i].StageCode, requiredStageCode, StringComparison.Ordinal))
            {
                requiredIndex = i;
                break;
            }
        }
        if (requiredIndex < 0) return TrailingAdvance.Unprovable;   // 顺序不可证

        for (var i = 0; i <= requiredIndex; i++)
        {
            var leg = run[i];
            if (!leg.LeadTimeResolved) return TrailingAdvance.Unprovable;
            if (leg.Hours < 0m) return TrailingAdvance.Unprovable;
            if (leg.Hours <= 0m) continue;

            StageLeadTimeFact? fact = null;
            foreach (var leadFact in request.StageLeadTimes)
            {
                if (leadFact is null) continue;
                if (leadFact.MaterialId != lpd.MaterialId) continue;
                if (!string.Equals(leadFact.StageCode, leg.StageCode, StringComparison.Ordinal)) continue;
                fact = leadFact;
                break;
            }
            if (fact is null || fact.IsLeadTimeOnly != true) return TrailingAdvance.Unprovable;

            if (!StageTimingNodeBuilder.TryAdvanceByWorkHours(
                    request, lpd, leg.StageCode, end, leg.Hours,
                    out var next, out _,
                    isLeadTimeOnly: true,
                    stageFactoryIdByDemandStage: constraints.StageFactoryIdByDemandStage))
            {
                return TrailingAdvance.Unprovable;
            }

            end = next;
        }

        return TrailingAdvance.Applied;
    }

    private static bool TryProveLeadTimeOnlyCompletion(
        DomainSolveRequest request,
        LogicalProductionDemand lpd,
        ConstraintContext constraints,
        string? batchKey,
        string requiredStageCode,
        IReadOnlyList<FinalTaskDraft> batchTasks,
        out decimal batchQty,
        out DateTime at,
        out string? fromStage,
        out decimal tailHours,
        out StageLeadTimeFact? tailFact)
    {
        batchQty = 0m;
        at = DateTime.MinValue;
        fromStage = null;
        tailHours = 0m;
        tailFact = null;

        // ① 已选真实链：本批 → 本需求 → 需求自述 Path（与 P4 `ResolveRequiredOperations` 同序）。
        var resolvedPath = TryResolveChosenPath(lpd, constraints, batchKey);
        if (resolvedPath is null) return false;

        var (graph, pathOps) = resolvedPath.Value;

        // ② time-only 身份（结构侧）：必要 Stage 在**真实链**上必须无工序。
        foreach (var (_, node) in pathOps)
        {
            if (string.Equals(node.StageCode, requiredStageCode, StringComparison.Ordinal)) return false;
        }

        // ② time-only 身份（事实侧）+ 匹配 LT：解析口径与 `StageTimingNodeBuilder` 同源。
        var tailIndex = new Dictionary<(int MaterialId, string StageCode), StageLeadTimeFact>();
        foreach (var leadFact in request.StageLeadTimes)
        {
            if (leadFact is null) continue;
            if (!string.Equals(leadFact.StageCode, requiredStageCode, StringComparison.Ordinal)) continue;
            tailIndex[(leadFact.MaterialId, leadFact.StageCode ?? string.Empty)] = leadFact;
        }

        var (hours, level) = StageTimingNodeBuilder.ResolveLeadTime(tailIndex, lpd.MaterialId, requiredStageCode);
        var fact = tailIndex.GetValueOrDefault((lpd.MaterialId, requiredStageCode));
        if (fact is null || fact.IsLeadTimeOnly != true) return false;
        if (string.Equals(level, StageTimingNodeBuilder.MissingLevel, StringComparison.Ordinal)) return false;
        if (hours < 0m) return false;   // 负 LT 会让时钟倒退 ⇒ 不作可消费时间

        // ④ 完整必要 OP：链上每道工序都必须在本批落定；同 OP 多笔必须可证独立。
        var minQty = decimal.MaxValue;
        var maxEnd = DateTime.MinValue;
        foreach (var (_, node) in pathOps)
        {
            var pieces = new List<FinalTaskDraft>();
            foreach (var task in batchTasks)
            {
                if (task is null) continue;
                if (!string.Equals(task.StageCode, node.StageCode, StringComparison.Ordinal)) continue;
                if (!string.Equals(task.OperationCode, node.OperationCode, StringComparison.Ordinal)) continue;
                pieces.Add(task);
            }

            if (pieces.Count == 0) return false;   // 缺整道必要 OP ⇒ 不得发事件
            if (!TrySumIndependentPieces(pieces, out var qty)) return false;

            if (lpd.NetOutputQty > 0m && qty > lpd.NetOutputQty) qty = lpd.NetOutputQty;
            if (qty < minQty) minQty = qty;

            foreach (var task in pieces)
            {
                if (task.PlannedEndTime > maxEnd) maxEnd = task.PlannedEndTime;
            }
        }
        if (minQty == decimal.MaxValue) return false;

        // ⑤ 链尾身份：DAG 汇点必须唯一（不猜「最后有 Task 的那个 Stage」）。
        var hasSuccessor = new HashSet<OperationNodeKey>();
        foreach (var edges in graph.Dependencies.Values)
        {
            if (edges is null) continue;
            foreach (var edge in edges)
            {
                if (edge is null) continue;
                hasSuccessor.Add(edge.From);   // `Dependencies` 的值是前驱边：出现过 `From` ⇒ 该节点有后继
            }
        }

        OperationNodeKey? sink = null;
        foreach (var (key, _) in pathOps)
        {
            if (hasSuccessor.Contains(key)) continue;
            if (sink is not null) return false;   // 多个汇点 ⇒ 链尾不唯一
            sink = key;
        }
        if (sink is null) return false;

        fromStage = graph.Operations[sink.Value].StageCode;
        batchQty = minQty;
        at = maxEnd;
        tailHours = hours;
        tailFact = fact;
        return true;
    }

    /// <summary>
    /// 同一 `(Stage, OP)` 内多笔 Task 的**可用量**：判「合法独立片」还是「同一物理片的重复表示」。
    ///
    /// <para><b>判据 = 真实执行身份，不是时间</b>（0号位 v2.29 §2.2 明确不认可时间区间判据：
    /// 「时间相邻/不重叠不证物理独立，重叠也不证重复」）：</para>
    /// <list type="number">
    ///   <item>`ExecutionBatchDraftKey` **不同** ⇒ 不同物理批 ⇒ 独立生产 ⇒ **累加**；</item>
    ///   <item>同一物理批内，`StageExecutionBatchDraftKey` **互不相同且都非空**
    ///         ⇒ 独立 Stage 执行批（MES 工单级）⇒ **累加**；</item>
    ///   <item>其余（同批同 Stage 批 / 有键为空 / 有重复键）⇒ **无法证明是两次独立生产**
    ///         ⇒ 不可判，保守取 **max**，**绝不静默累加**。</item>
    /// </list>
    ///
    /// <para>⚠ 为什么同批同 Stage 批不累加：Phase4 的有限拆分（`TrySplitOperation`）与
    /// 「同一物理片被记录两次」在现有 Task 载体上**同形**（同批键、同 OP），无法区分。
    /// 按 v2.29「缺证据诚实不可判，不猜」⇒ 取保守值；要判定请补真实 Slice/ATS/Allocation 身份。</para>
    ///
    /// <para>⚠ 本方法只看 Task 自带身份，不引入路由图；「整道必要 OP 缺失」仍看不出来。</para>
    /// </summary>
    private static decimal SumNonOverlappingPieces(IEnumerable<FinalTaskDraft> pieces)
    {
        // 可证独立 ⇒ 累加；不可证 ⇒ 核心已在歧义组内取保守 max（本函数必须给出一个数）。
        TrySumIndependentPieces(pieces, out var total);
        return total;
    }

    /// <summary>
    /// 同 `(Stage, OP)` 多笔 Task 的**可证独立量** —— 供给时间线与 P4 完成判定**共用同一份判据**
    /// （0号位 v2.29 §2.2「统一必要完成判据」「不得仅按 max/min/sum 或时段判断」）。
    ///
    /// <para>返回 <c>true</c> ⇒ 能证明是独立生产，<paramref name="total"/> 为累加值；
    /// 返回 <c>false</c> ⇒ **无法证明**（同物理批且 Stage 批键缺失/重复）。
    /// 调用方按各自语义处理不可证：供给时间线取保守 max（不能不给数），
    /// P4 判**不可判**（不给数、不改事实）。</para>
    ///
    /// <para>判据见 <see cref="SumNonOverlappingPieces"/> 的三条：物理批不同 ⇒ 累加；
    /// 同批但 Stage 执行批互不相同且非空 ⇒ 累加；其余 ⇒ 不可证。</para>
    /// </summary>
    internal static bool TrySumIndependentPieces(IEnumerable<FinalTaskDraft> pieces, out decimal total)
    {
        // 同一 FinalDraftId 出现多次 ⇒ 同一条 Task 被重复喂入，先按身份去重（不是按时间猜）。
        var list = new List<FinalTaskDraft>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var piece in pieces)
        {
            if (piece is null) continue;
            var id = piece.FinalDraftId;
            if (!string.IsNullOrEmpty(id) && !seenIds.Add(id)) continue;
            list.Add(piece);
        }

        total = 0m;
        if (list.Count == 0) return true;

        var provable = true;

        // ① 先按**真实物理批**分组：不同物理批 = 独立生产。
        foreach (var byBatch in list.GroupBy(
                     p => p.ExecutionBatchDraftKey ?? string.Empty, StringComparer.Ordinal))
        {
            var batchPieces = byBatch.ToList();
            if (batchPieces.Count == 1)
            {
                total += batchPieces[0].Quantity;
                continue;
            }

            // ② 同一物理批内多笔：只有 Stage 批键**互不相同且都非空**才能证明独立。
            var stageKeys = batchPieces
                .Select(p => p.StageExecutionBatchDraftKey)
                .ToList();

            var allNonEmpty = stageKeys.All(k => !string.IsNullOrEmpty(k));
            var allDistinct = allNonEmpty
                              && stageKeys.Distinct(StringComparer.Ordinal).Count() == batchPieces.Count;

            if (allDistinct)
            {
                total += batchPieces.Sum(p => p.Quantity);   // 独立 Stage 执行批 ⇒ 累加
            }
            else
            {
                provable = false;
                total += batchPieces.Max(p => p.Quantity);   // 不可证 ⇒ 保守值（不放大）
            }
        }

        return provable;
    }

    /// <summary>来源标识序号部分：`LINEAGE:{seq}` 取数值；其它来源按字典序排在后面。</summary>
    private static long SourceOrderNumber(string sourceId)
    {
        var colon = sourceId.IndexOf(':');
        return colon > 0 && long.TryParse(sourceId.AsSpan(colon + 1), out var number)
            ? number
            : long.MaxValue;
    }

    private static int SourceOrderKind(string sourceId)
        => SourceOrderNumber(sourceId) == long.MaxValue ? 1 : 0;

    /// <summary>
    /// 按**子需求键**建其共享供给时间表：`AllocationLineage` 中同一原始 `DemandKey` 的非 Task 供给
    /// （库存按计划起点；其它未知时间不入账）＋ 我方物理批（同批多 OP 一次、按必要 Stage 过滤）。
    /// </summary>
    internal static List<SupplyEvent> BuildTimelineForDemand(
        DomainSolveRequest request,
        IEnumerable<FinalTaskDraft>? scheduledTasks,
        string childDemandKey,
        // 0号位 v2.28 §一（甲）：传了 constraints 才启用「必要 Stage 无工序 ⇒ 前段产出 + 适用 LT」。
        ConstraintContext? constraints = null)
    {
        // 保留原入口（逐键扫描）。批量调用方（如 P5 跨物料校正逐子件）请改用索引版，
        // 否则「子件数 × 全量任务/需求/血缘」会退化到分钟级（2026-12-10 实测 40+ 分钟）。
        var lpd = request.LogicalProductionDemands
            .FirstOrDefault(d => string.Equals(d.LogicalDemandKey, childDemandKey, StringComparison.Ordinal));
        var childTasks = (scheduledTasks ?? Enumerable.Empty<FinalTaskDraft>())
            .Where(t => t is not null && string.Equals(t.SourceDraftId, childDemandKey, StringComparison.Ordinal))
            .ToList();
        var lineageRowsAll = new List<AllocationLineage>();
        if (lpd is not null && !string.IsNullOrEmpty(lpd.DemandKey))
        {
            foreach (var row in request.AllocationLineage ?? Array.Empty<AllocationLineage>())
            {
                if (row is not null
                    && string.Equals(row.DemandKey, lpd.DemandKey, StringComparison.Ordinal))
                {
                    lineageRowsAll.Add(row);
                }
            }
        }

        return BuildTimelineForDemandCore(request, lpd, childTasks, lineageRowsAll, constraints);
    }

    /// <summary>
    /// **索引版入口（P2 试批用）**（2026-12-11，0号位 v1.5 A2-②）：
    /// 需求与血缘索引挂在 `constraints` 上、一次求解建一次；本方法不再全表扫描。
    /// 返回值与 <see cref="BuildTimelineForDemand"/> **逐字一致**（同键重复取首条；血缘按
    /// `lpd.DemandKey` 过滤并保持原顺序）。
    /// </summary>
    internal static List<SupplyEvent> BuildTimelineForDemandIndexed(
        DomainSolveRequest request,
        IEnumerable<FinalTaskDraft>? scheduledTasks,
        string childDemandKey,
        ConstraintContext constraints)
    {
        EnsureSupplyIndexes(request, constraints);

        var lpd = constraints.SupplyDemandByKey!.TryGetValue(childDemandKey, out var found) ? found : null;

        // 2026-12-12（0号位 v1.10 §3）：**撤回下标缓存消费分支**（r15010 的正确性回退）。
        //   原因：P2 的 `scheduledTasks` **不是 append-only**（`Clear/AddRange` 采纳胜者、`RemoveAt` 摘除、
        //   `AddRange` 合批、`Insert` 回滚都会换序/删后补齐；Count 未变时缓存不会失效）
        //   ⇒ 按「`Processed` 只增、按下标取」会读到别的需求的 Task。
        //   恢复逐次按 `SourceDraftId` 筛选（与 r15010 前既有逻辑逐字一致）；该优化留 M19/G5 长期项。
        var childTasks = (scheduledTasks ?? Enumerable.Empty<FinalTaskDraft>())
            .Where(t => t is not null && string.Equals(t.SourceDraftId, childDemandKey, StringComparison.Ordinal))
            .ToList();

        IReadOnlyList<AllocationLineage> lineageRowsAll = Array.Empty<AllocationLineage>();
        if (lpd is not null
            && !string.IsNullOrEmpty(lpd.DemandKey)
            && constraints.SupplyLineageByDemandKey!.TryGetValue(lpd.DemandKey, out var rows))
        {
            lineageRowsAll = rows;
        }

        return BuildTimelineForDemandCore(request, lpd, childTasks, lineageRowsAll, constraints);
    }

    /// <summary>
    /// 建一次「需求键 → 需求」「血缘 DemandKey → 血缘行」索引（挂在 constraints 上，单次求解复用）。
    /// </summary>
    internal static void EnsureSupplyIndexes(DomainSolveRequest request, ConstraintContext constraints)
    {
        if (constraints.SupplyDemandByKey is not null && constraints.SupplyLineageByDemandKey is not null)
        {
            return;
        }

        var byKey = new Dictionary<string, LogicalProductionDemand>(StringComparer.Ordinal);
        foreach (var demand in request.LogicalProductionDemands)
        {
            if (demand is null || string.IsNullOrEmpty(demand.LogicalDemandKey)) continue;
            byKey.TryAdd(demand.LogicalDemandKey, demand);   // 同键重复 ⇒ 首条（与原 FirstOrDefault 一致）
        }

        var lineageByDemandKey = new Dictionary<string, List<AllocationLineage>>(StringComparer.Ordinal);
        foreach (var row in request.AllocationLineage ?? Array.Empty<AllocationLineage>())
        {
            if (row is null || string.IsNullOrEmpty(row.DemandKey)) continue;
            if (!lineageByDemandKey.TryGetValue(row.DemandKey, out var list))
            {
                list = new List<AllocationLineage>();
                lineageByDemandKey[row.DemandKey] = list;
            }
            list.Add(row);   // 保持原顺序
        }

        constraints.SupplyLineageByDemandKey = lineageByDemandKey;
        constraints.SupplyDemandByKey = byKey;
    }

    /// <summary>
    /// **索引版**（2026-12-10）：调用方已把 `lpd / 该子件的 Task / 该需求的血缘行` 预先索引好，
    /// 本方法不再扫全量集合。语义与 <see cref="BuildTimelineForDemand"/> 逐字一致。
    /// </summary>
    internal static List<SupplyEvent> BuildTimelineForDemandCore(
        DomainSolveRequest request,
        LogicalProductionDemand? lpd,
        IReadOnlyList<FinalTaskDraft> childTasks,
        IReadOnlyList<AllocationLineage> lineageRowsAll,
        ConstraintContext? constraints = null)
    {

        var nonTask = new List<(decimal Quantity, DateTime? AvailableAt, string? SupplyType, string SourceId)>();
        if (lpd is not null && !string.IsNullOrEmpty(lpd.DemandKey))
        {
            var lineageRows = (IReadOnlyList<AllocationLineage>)lineageRowsAll;

            // 0号位 v2.24 §2.3（2026-12-08）：同 `AllocationSequence` 多行**不得坍缩**成同一个来源键。
            //   旧写法一律 `LINEAGE:{seq}` ⇒ 两行同 seq 在四账里是同一来源、同一事件，
            //   「谁占的、什么时候到」全部混淆（余额扣减对重复事件无身份）。
            //   规则：**仅当该 seq 出现多行**时加 `#{序号}` 后缀；唯一 seq 保持原键 ⇒ 绝大多数需求零回归。
            var lineageRowCounts = new Dictionary<long, int>();
            foreach (var row in lineageRows)
            {
                lineageRowCounts[row.AllocationSequence] = lineageRowCounts.GetValueOrDefault(row.AllocationSequence) + 1;
            }

            var lineageOrdinals = new Dictionary<long, int>();
            foreach (var row in lineageRows)
            {
                var lineageOrdinal = lineageOrdinals.GetValueOrDefault(row.AllocationSequence);
                lineageOrdinals[row.AllocationSequence] = lineageOrdinal + 1;
                var lineageSourceId = lineageRowCounts[row.AllocationSequence] > 1
                    ? $"LINEAGE:{row.AllocationSequence}#{lineageOrdinal}"
                    : $"LINEAGE:{row.AllocationSequence}";
                nonTask.Add((row.Quantity, row.AvailableTime, row.SupplyType, lineageSourceId));
            }
        }

        var tasks = childTasks;

        return BuildTimeline(nonTask, tasks, request.PlanningStart, lpd?.RequiredStageCode,
            request, lpd, constraints);
    }

    /// <summary>
    /// 从供给时间表中按 FIFO 取出 <c>[skipQty, skipQty+takeQty)</c> 这一段，返回**逐来源**的数量。
    /// <para>用于把父件的预留归属到具体供给来源（库存/某批），而不是只记一个总量。</para>
    /// </summary>
    internal static List<(string SourceId, decimal Qty)> AllocateRange(
        IReadOnlyList<SupplyEvent> timeline, decimal skipQty, decimal takeQty)
    {
        var rows = new List<(string SourceId, decimal Qty)>();
        if (takeQty <= 0m) return rows;

        var skip = skipQty > 0m ? skipQty : 0m;
        var remaining = takeQty;

        foreach (var supply in timeline)
        {
            if (supply.Qty <= 0m) continue;

            if (skip >= supply.Qty)
            {
                skip -= supply.Qty;
                continue;
            }

            var available = supply.Qty - skip;
            skip = 0m;

            var take = available < remaining ? available : remaining;
            if (take > 0m)
            {
                rows.Add((supply.SourceId, take));
                remaining -= take;
            }

            if (remaining <= 0m) break;
        }

        return rows;
    }

    /// <summary>
    /// 逐边计算下界：<c>max_e( τ_e + lag_e )</c>，其中 τ_e = 累计供给首次 ≥
    /// (该子件已消费量 + 本边必要量) 的时点。成功时输出本次应登记的预留（尚未生效）。
    ///
    /// <para><b>前缀口径（2026-12-04 修）</b>：优先用 <paramref name="businessPrefixByChild"/>
    /// （= 按**父件业务顺序**累计到本父件为止的必要量），**不再**用「已落定量 + 自己」——
    /// 后者会让「后序父件先落定」变成事实上的业务优先级（0号位 v2.16/v2.17「逐父顺序不得新造业务优先级」）。
    /// 未提供（父件顺序不可知 / 存在多义边）⇒ 显式失败 <c>K06_ORDER_UNRESOLVED</c>，不再回落技术顺序。</para>
    ///
    /// <para><b>总量守恒闸（0号位 v2.20 §3.1）</b>：时间前缀按业务顺序算，但**任何父件**
    /// （含后序已先提交者）的已提交量 + 本边剩余量不得超过可证明供给总量；否则先提交的
    /// 父件会把后修复的父件挤成超额（B 先交 40、A 再要 40、供给 60 ⇒ 总提交 80）。
    /// 命中即 <c>K06_SHARED_SUPPLY_UNREACHED</c>，由调用方局部未闭合。</para>
    /// </summary>
    internal static bool TryComputeEdgeFloors(
        IReadOnlyList<(string ChildKey, decimal RequiredQty, decimal LagMinutes)> edges,
        Func<string, List<SupplyEvent>> timelineForChild,
        IReadOnlyDictionary<string, decimal> consumedByChild,
        out DateTime floor,
        out Dictionary<string, decimal> reservations,
        out IReadOnlyList<string> failures,
        IReadOnlyDictionary<string, decimal>? businessPrefixByChild = null,
        IReadOnlyDictionary<string, decimal>? ownCommittedByChild = null,
        IReadOnlyDictionary<string, decimal>? requestedQtyByChild = null,
        Func<string, SupplyFactKind>? supplyFactKindForChild = null,
        IReadOnlyDictionary<(string ChildKey, string SourceId), decimal>? committedBySource = null)
        => TryComputeEdgeFloorsCore(
            edges, timelineForChild, consumedByChild,
            out floor, out reservations, out failures, out _,
            businessPrefixByChild, ownCommittedByChild, requestedQtyByChild,
            supplyFactKindForChild, committedBySource);

    /// <summary>
    /// 同上，但**同时带出检查时选中的逐来源份额**（0号位 v2.23 §2.1）。
    /// 提交点必须提交这份预留本身，禁止再用 `AllocateRange(timeline, 已消费总量, take)` 重推来源。
    /// </summary>
    internal static bool TryComputeEdgeFloors(
        IReadOnlyList<(string ChildKey, decimal RequiredQty, decimal LagMinutes)> edges,
        Func<string, List<SupplyEvent>> timelineForChild,
        IReadOnlyDictionary<string, decimal> consumedByChild,
        out DateTime floor,
        out Dictionary<string, decimal> reservations,
        out IReadOnlyList<string> failures,
        out List<SupplyReservation> reservationDetails,
        IReadOnlyDictionary<string, decimal>? businessPrefixByChild = null,
        IReadOnlyDictionary<string, decimal>? ownCommittedByChild = null,
        IReadOnlyDictionary<string, decimal>? requestedQtyByChild = null,
        Func<string, SupplyFactKind>? supplyFactKindForChild = null,
        IReadOnlyDictionary<(string ChildKey, string SourceId), decimal>? committedBySource = null)
        => TryComputeEdgeFloorsCore(
            edges, timelineForChild, consumedByChild,
            out floor, out reservations, out failures, out reservationDetails,
            businessPrefixByChild, ownCommittedByChild, requestedQtyByChild,
            supplyFactKindForChild, committedBySource);

    private static bool TryComputeEdgeFloorsCore(
        IReadOnlyList<(string ChildKey, decimal RequiredQty, decimal LagMinutes)> edges,
        Func<string, List<SupplyEvent>> timelineForChild,
        IReadOnlyDictionary<string, decimal> consumedByChild,
        out DateTime floor,
        out Dictionary<string, decimal> reservations,
        out IReadOnlyList<string> failures,
        out List<SupplyReservation> reservationDetails,
        IReadOnlyDictionary<string, decimal>? businessPrefixByChild,
        IReadOnlyDictionary<string, decimal>? ownCommittedByChild,
        IReadOnlyDictionary<string, decimal>? requestedQtyByChild,
        Func<string, SupplyFactKind>? supplyFactKindForChild,
        IReadOnlyDictionary<(string ChildKey, string SourceId), decimal>? committedBySource)
    {
        floor = DateTime.MinValue;
        reservations = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var details = new List<SupplyReservation>();
        reservationDetails = details;
        var failing = new List<string>();
        // 同一次调用内、同一子件多条边的候选预留（按来源 FIFO 占用），避免后一条边重复吃同一来源。
        var pendingBySource = new Dictionary<(string ChildKey, string SourceId), decimal>();

        foreach (var edge in edges)
        {
            if (edge.RequiredQty <= 0m) continue;   // 阈值为 0/负 ⇒ 对数量无约束，交由既有时间口径
            var timeline = timelineForChild(edge.ChildKey);

            // 0号位 v2.20 §3.1：总量守恒闸（见方法注释）。先提交的父件（含后序）不得被本父件挤成超额。
            var totalSupply = 0m;
            foreach (var supply in timeline) totalSupply += supply.Qty;
            var totalCommitted = consumedByChild.TryGetValue(edge.ChildKey, out var already) ? already : 0m;
            var ownCommitted = ownCommittedByChild is not null
                               && ownCommittedByChild.TryGetValue(edge.ChildKey, out var own) ? own : 0m;
            var ownRemaining = Math.Max(0m, edge.RequiredQty - ownCommitted);
            // 0号位 v2.21 §3.1-3：本次实际候选批的必要量（按合法父批折算），
            //   不能把全边剩余量一概当作本次批的需求（否则父剩 40、可用 20、合法 20 批会被误阻断）。
            var requested = requestedQtyByChild is not null
                ? Math.Max(0m, requestedQtyByChild.TryGetValue(edge.ChildKey, out var req) ? req : 0m)
                : ownRemaining;
            // 0号位 v2.22 §2.2：**明确合法可用量 0**（显式 0 行/已全部耗尽）必须判 UNREACHED，
            //   不得与「没有任何供给事实 / 时间未知」统一成 UNKNOWN；后者才允许保守下界。
            var factKind = supplyFactKindForChild?.Invoke(edge.ChildKey) ?? SupplyFactKind.None;
            if (totalSupply <= 0m && factKind == SupplyFactKind.KnownZero)
            {
                failing.Add($"{edge.ChildKey}:K06_SHARED_SUPPLY_UNREACHED(0/{totalCommitted + requested})");
                continue;
            }

            // 台账没有任何供给事件（LT-only / 纯计时）⇒ 不能判「数量不足」，交给下方 UNKNOWN 走保守下界。
            if (totalSupply > 0m && totalCommitted + requested > totalSupply)
            {
                failing.Add($"{edge.ChildKey}:K06_SHARED_SUPPLY_UNREACHED({totalSupply}/{totalCommitted + requested})");
                continue;
            }

            // 0号位 v2.19 §2.2 / §2.3：**没有可证明的业务顺序前缀 ⇒ 不得回落「已落定量 + 本边」**。
            //   旧口径的「已落定量」来自 Solver 技术落定先后，会把技术顺序冒充业务优先级；
            //   这里改为显式失败（K06_ORDER_UNRESOLVED），由调用方走「保守下界 + 留痕 / 局部未闭合」，
            //   绝不静默用技术顺序算供给前缀。
            var pending = reservations.TryGetValue(edge.ChildKey, out var pend) ? pend : 0m;
            if (businessPrefixByChild is null)
            {
                failing.Add($"{edge.ChildKey}:K06_ORDER_UNRESOLVED");
                continue;
            }
            if (!businessPrefixByChild.TryGetValue(edge.ChildKey, out var businessPrefix))
            {
                failing.Add($"{edge.ChildKey}:K06_ORDER_UNRESOLVED(no-prefix)");
                continue;
            }
            // 时点位置 = max(业务前缀, **已提交总量 + 本次请求**)，再叠加同调用多边 pending。
            //   v2.21 §3.1-1：后序父件已先实际承接时，本次消费必须排在其已提交量之后
            //   （业务前缀只解决「谁优先」，不能把已被占用的份额当作仍可用）。
            //   v2.21 §3.1-3：业务前缀里「本边全量需求」要换成**本次批的实际必要量**，
            //     否则父剩 40、可用 20、合法 20 批会被全边剩余量误阻断。
            var selfNeeded = requestedQtyByChild is not null ? requested : edge.RequiredQty;
            var effectiveBusinessPrefix = Math.Max(0m, businessPrefix - edge.RequiredQty + selfNeeded);
            var allocationPrefix = totalCommitted + requested;
            var prefix = (effectiveBusinessPrefix > allocationPrefix ? effectiveBusinessPrefix : allocationPrefix) + pending;

            DateTime? readyAt = null;
            decimal cumulative = 0m;
            // 逐来源账必须与「已提交总量」对得上；测试/旧调用只填总量时退回总量前缀口径，
            // 避免把已消费的份额误当可用（0号位 v2.22 §2.1：不证明时不得虚假提前）。
            var sourceCommittedTotal = committedBySource is null
                ? 0m
                : committedBySource
                    .Where(kv => string.Equals(kv.Key.ChildKey, edge.ChildKey, StringComparison.Ordinal))
                    .Sum(kv => kv.Value);
            // 0号位 v2.24 §2.1-3（2026-12-08）：**账本矛盾不得由 FIFO 兜底**。
            //   旧写法 `totalCommitted <= 0m || |source − total| <= tol` 有两个口子：
            //     ① 总量为 0、来源账却有正量 ⇒ 照样进逐来源分支（等于承认一份不存在的消费）；
            //     ② 对不上就退回前缀口径继续分配 —— 用错位的账算出「可执行」的预留，
            //        提交时必然与四账分叉。0号位 判：不能安全证明即**不得继续**。
            //   现口径：
            //     · 未提供逐来源账（旧调用/兼容分支）⇒ 仍走前缀口径；
            //     · 提供了但对不上 ⇒ **明确失败**（不分配、不出预留），由调用方走局部未闭合。
            var usePerSource = committedBySource is not null;
            if (usePerSource && Math.Abs(sourceCommittedTotal - totalCommitted) > 0.0001m)
            {
                failing.Add($"{edge.ChildKey}:K06_RESERVATION_DETAIL_MISMATCH("
                            + $"sourceCommitted={sourceCommittedTotal},total={totalCommitted})");
                continue;
            }
            if (usePerSource)
            {
                // ── 0号位 v2.24 §2.1-3（2026-12-08）：非负 / 来源存在 / 容量必须一起核 ──
                //   只核「合计相等」不够：负值、已失效来源、超容量都能让合计碰巧对上。
                //   与 P5 `TryComputeReadyTimesBySource` 同一组判据，两阶段口径从此一致。
                var capacityBySource = new Dictionary<string, decimal>(StringComparer.Ordinal);
                foreach (var supply in timeline)
                {
                    capacityBySource[supply.SourceId] = capacityBySource.GetValueOrDefault(supply.SourceId) + supply.Qty;
                }

                string? ledgerDefect = null;
                foreach (var kv in committedBySource)
                {
                    if (!string.Equals(kv.Key.ChildKey, edge.ChildKey, StringComparison.Ordinal)) continue;
                    if (kv.Value < -0.0001m)
                    {
                        ledgerDefect = $"{edge.ChildKey}:K06_RESERVATION_DETAIL_MISMATCH(negative-source={kv.Key.SourceId},qty={kv.Value})";
                        break;
                    }
                    if (kv.Value == 0m) continue;
                    if (!capacityBySource.TryGetValue(kv.Key.SourceId, out var capacity))
                    {
                        ledgerDefect = $"{edge.ChildKey}:K06_RESERVATION_DETAIL_MISMATCH(source-not-live={kv.Key.SourceId})";
                        break;
                    }
                    if (kv.Value > capacity + 0.0001m)
                    {
                        ledgerDefect = $"{edge.ChildKey}:K06_RESERVATION_DETAIL_MISMATCH(source-over-capacity={kv.Key.SourceId}:{kv.Value}/{capacity})";
                        break;
                    }
                }

                if (ledgerDefect is not null)
                {
                    failing.Add(ledgerDefect);
                    continue;
                }

                // 0号位 v2.22 §2.1：已提交量不一定是**连续前缀**（释放会形成来源空洞）。
                //   逐来源扣掉真实已提交 + 本调用候选预留后，再求最早累计足量；
                //   `prefix`（总量 skip）只用于守恒闸与诊断，不再作为可用量位置。
                var available = new List<SupplyEvent>(timeline.Count);
                foreach (var supply in timeline)
                {
                    var committed = committedBySource.TryGetValue((edge.ChildKey, supply.SourceId), out var c) ? c : 0m;
                    var reserved = pendingBySource.TryGetValue((edge.ChildKey, supply.SourceId), out var r) ? r : 0m;
                    var left = supply.Qty - committed - reserved;
                    if (left > 0m) available.Add(new SupplyEvent(supply.At, left, supply.SourceId));
                }

                foreach (var supply in available)
                {
                    cumulative += supply.Qty;
                    if (cumulative >= requested)
                    {
                        readyAt = supply.At;
                        break;
                    }
                }

                if (readyAt is not null)
                {
                    var take = requested;
                    foreach (var supply in available)
                    {
                        if (take <= 0m) break;
                        var used = supply.Qty < take ? supply.Qty : take;
                        var key = (edge.ChildKey, supply.SourceId);
                        pendingBySource[key] = pendingBySource.GetValueOrDefault(key) + used;
                        // 0号位 v2.23 §2.1：把**本边真正选中的来源**带出去，提交点照此提交，不重推。
                        details.Add(new SupplyReservation(edge.ChildKey, supply.SourceId, used));
                        take -= used;
                    }
                }
                else
                {
                    var code = cumulative <= 0m
                        ? (totalSupply > 0m || factKind == SupplyFactKind.KnownZero
                            ? "K06_SHARED_SUPPLY_UNREACHED"
                            : "K06_SHARED_SUPPLY_UNKNOWN")
                        : "K06_SHARED_SUPPLY_UNREACHED";
                    failing.Add($"{edge.ChildKey}:{code}({cumulative}/{requested})"
                                + (factKind == SupplyFactKind.InvalidNegative ? "｜非法负数量行" : string.Empty));
                    continue;
                }
            }
            else
            {
                foreach (var supply in timeline)
                {
                    cumulative += supply.Qty;
                    if (cumulative >= prefix)
                    {
                        readyAt = supply.At;
                        break;
                    }
                }

                // 0号位 v2.23 §2.1：退回前缀口径时同样要**带出本次选中的来源**——
                //   时点按「累计首次 ≥ prefix」算，本边就占 [prefix-requested, prefix) 这一段。
                //   若这里不给明细，提交点又会在别的位置重推，两账必然分叉。
                if (readyAt is not null && requested > 0m)
                {
                    foreach (var allocated in AllocateRange(timeline, prefix - requested, requested))
                    {
                        details.Add(new SupplyReservation(edge.ChildKey, allocated.SourceId, allocated.Qty));
                    }
                }
            }

            if (readyAt is null)
            {
                // 台账里没有任何可用供给（LT-only / 纯计时 / 未装载）⇒ 不能断言「数量不足」，
                // 只能判「台账不可判」，由调用方走保守下界（max 子件完工）；
                // 有供给但累计仍不足 ⇒ 才是真正的数量不足（局部未闭合）。
                var code = cumulative <= 0m
                    ? (factKind == SupplyFactKind.KnownZero
                        ? "K06_SHARED_SUPPLY_UNREACHED"
                        : "K06_SHARED_SUPPLY_UNKNOWN")
                    : "K06_SHARED_SUPPLY_UNREACHED";
                failing.Add($"{edge.ChildKey}:{code}({cumulative}/{prefix})"
                            + (factKind == SupplyFactKind.InvalidNegative ? "｜非法负数量行" : string.Empty));
                continue;
            }

            var candidate = readyAt.Value.AddMinutes((double)edge.LagMinutes);
            if (candidate > floor) floor = candidate;
            reservations[edge.ChildKey] =
                (reservations.TryGetValue(edge.ChildKey, out var sum) ? sum : 0m) + requested;
        }

        failures = failing;
        return failing.Count == 0;
    }

    /// <summary>
    /// **按父件业务顺序算出「累计到本父件为止」的必要量前缀**（0号位 v2.16 §3 / v2.17 §2）。
    ///
    /// <para>顺序依据 = `LogicalProductionDemands.DemandSequence`（2号位 给定的业务顺序），
    /// **不是**「谁先落定」——后者会让技术执行顺序变成业务优先级。</para>
    ///
    /// <para><b>不猜</b>：本父件顺序未知、或该子件存在多义边、或有父件顺序未知 ⇒ 返回 <c>null</c>。
    /// 调用方**不得**再回落「已消费量 + 本边」（那是 Solver 技术落定顺序冒充业务优先级），
    /// 只能走「保守下界 + 留痕」；若数量不足或身份不能证明，则局部未闭合。</para>
    ///
    /// <para>前缀口径（0号位 v2.19 §2.2）：本父件自己的必要量按边需求计入；**前序父件只计
    /// <see cref="ConstraintContext.SharedSupplyCommittedByEdge"/> 中真实已提交的量**——
    /// 前序父件失败/零落定/撤销后，其计划需求不得继续占住共享份额。</para>
    /// </summary>
    internal static Dictionary<string, decimal>? TryComputeBusinessPrefixes(
        DomainSolveRequest request,
        ConstraintContext constraints,
        string parentKey,
        IReadOnlyCollection<string> childKeys)
    {
        var orderByKey = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var demand in request.LogicalProductionDemands ?? new List<LogicalProductionDemand>())
        {
            if (demand?.LogicalDemandKey is { Length: > 0 } key)
            {
                orderByKey.TryAdd(key, demand.DemandSequence);
            }
        }

        var hasMyOrder = orderByKey.TryGetValue(parentKey, out var myOrder);

        var result = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var child in childKeys)
        {
            decimal sum = 0m;
            foreach (var kv in constraints.CrossMaterialEdges)
            {
                if (!string.Equals(kv.Key.Child, child, StringComparison.Ordinal)) continue;
                if (constraints.CrossMaterialEdgeAmbiguous.Contains(kv.Key) || kv.Value.Count != 1) return null;

                var edge = kv.Value[0];
                if (edge.RequiredQty <= 0m) continue;

                var isSelf = string.Equals(kv.Key.Parent, parentKey, StringComparison.Ordinal);
                if (isSelf)
                {
                    // 本父件自己的必要量：按边需求计入（尚未提交，属当前候选的计划预留）。
                    // 只有本父件消费该子件 ⇒ 不需要业务顺序，直接可算。
                    sum += edge.RequiredQty;
                    continue;
                }

                // 有其它父件参与同一子件 ⇒ 必须有可证明的业务顺序及前序已提交量。
                if (!hasMyOrder) return null;
                if (!orderByKey.TryGetValue(kv.Key.Parent, out var parentOrder)) return null;

                // 同序并列 ⇒ 无法判定谁先 ⇒ 不猜，整体回落保守口径。
                if (parentOrder == myOrder) return null;

                if (parentOrder < myOrder)
                {
                    // 0号位 v2.19 §2.2：前序父件只累计**真实已提交**量；
                    // 失败/零落定/撤销的计划需求不得继续占位（否则 B 会为已释放的 A 份额让路）。
                    if (constraints.SharedSupplyCommittedByEdge.TryGetValue((kv.Key.Parent, child), out var committed))
                    {
                        sum += committed;
                    }
                }
            }
            result[child] = sum;
        }

        return result;
    }

    /// <summary>
    /// **扣掉「其它父件」之后的可用供给**（0号位 v2.22 §2.1）：
    /// 按来源逐笔减去**除 <paramref name="parentKey"/> 以外**各父件在该子件上的已提交量，
    /// 返回剩余为正的供给事件（保持时间序）。自己的承接**不扣**，否则会把自己的份额当成被别人吃掉。
    ///
    /// <para>P5 的「逐父来源余额」与 §3.1 跨父释放候选共用本方法 —— 只有一份实现，
    /// 不允许各写一遍公式（两份实现必然漂移）。</para>
    /// </summary>
    internal static List<SupplyEvent> AvailableAfterOthers(
        ConstraintContext constraints,
        string childKey,
        string parentKey,
        IReadOnlyList<SupplyEvent> timeline,
        IReadOnlyCollection<string> allParents)
    {
        var available = new List<SupplyEvent>(timeline.Count);
        foreach (var supply in timeline)
        {
            var occupiedByOthers = 0m;
            foreach (var other in allParents)
            {
                if (string.Equals(other, parentKey, StringComparison.Ordinal)) continue;
                if (constraints.SharedSupplyCommittedByParentSource.TryGetValue(
                        (other, childKey, supply.SourceId), out var q) && q > 0m)
                {
                    occupiedByOthers += q;
                }
            }

            var left = supply.Qty - occupiedByOthers;
            if (left > 0m) available.Add(new SupplyEvent(supply.At, left, supply.SourceId));
        }

        return available;
    }

    /// <summary>
    /// **Run 内共享供给索引**（0号位 v2.23 §2.3）。
    ///
    /// <para>问题：P5 每个 child 都要扫一遍 `SharedSupplyConsumedBySource` /
    /// `SharedSupplyCommittedByParentSource` 全字典，`AvailableAfterOthers` 还要「每事件 × 每父件」内循环 ⇒
    /// 十万级需求下是二次复杂度。</para>
    ///
    /// <para>本索引**一次建、多处用**：按 child 预聚合「逐父逐来源」与「逐来源合计」，
    /// 之后每次查询都是 O(该 child 的来源数)，与全表规模无关。</para>
    ///
    /// <para><b>生命周期</b>：只读快照。台账写入后必须重建 —— 调用方在每次
    /// `ComputeLedgerReadyTimes` / 候选评价开始时建一次，不跨提交点复用。</para>
    /// </summary>
    internal sealed class SupplyLedgerIndex
    {
        private static readonly IReadOnlyDictionary<(string Parent, string Source), decimal> Empty
            = new Dictionary<(string, string), decimal>();

        private readonly Dictionary<string, Dictionary<(string Parent, string Source), decimal>> _byChildParentSource;
        private readonly Dictionary<string, Dictionary<string, decimal>> _sourceTotalByChild;

        private SupplyLedgerIndex(
            Dictionary<string, Dictionary<(string Parent, string Source), decimal>> byChildParentSource,
            Dictionary<string, Dictionary<string, decimal>> sourceTotalByChild)
        {
            _byChildParentSource = byChildParentSource;
            _sourceTotalByChild = sourceTotalByChild;
        }

        public static SupplyLedgerIndex Build(ConstraintContext constraints)
        {
            var byChildParentSource =
                new Dictionary<string, Dictionary<(string, string), decimal>>(StringComparer.Ordinal);
            var sourceTotalByChild =
                new Dictionary<string, Dictionary<string, decimal>>(StringComparer.Ordinal);

            foreach (var kv in constraints.SharedSupplyCommittedByParentSource)
            {
                if (kv.Value == 0m) continue;
                var child = kv.Key.Child;

                if (!byChildParentSource.TryGetValue(child, out var byPs))
                {
                    byChildParentSource[child] = byPs = new Dictionary<(string, string), decimal>();
                }
                var psKey = (kv.Key.Parent, kv.Key.SourceId);
                byPs[psKey] = byPs.GetValueOrDefault(psKey) + kv.Value;

                if (!sourceTotalByChild.TryGetValue(child, out var bySrc))
                {
                    sourceTotalByChild[child] = bySrc = new Dictionary<string, decimal>(StringComparer.Ordinal);
                }
                bySrc[kv.Key.SourceId] = bySrc.GetValueOrDefault(kv.Key.SourceId) + kv.Value;
            }

            return new SupplyLedgerIndex(byChildParentSource, sourceTotalByChild);
        }

        /// <summary>该 child 的逐父逐来源明细（无记录时返回空表，不做空判断）。</summary>
        public IReadOnlyDictionary<(string Parent, string Source), decimal> ForChild(string childKey)
            => _byChildParentSource.TryGetValue(childKey, out var d) ? d : Empty;

        /// <summary>该 child 在某来源上的**全部父件**已提交合计。</summary>
        public decimal SourceTotal(string childKey, string sourceId)
            => _sourceTotalByChild.TryGetValue(childKey, out var d)
               && d.TryGetValue(sourceId, out var q) ? q : 0m;
    }

    /// <summary>
    /// 索引版 `AvailableAfterOthers`：占用方 = 「该来源全部父件合计 − 本父自己的份额」，
    /// 单次 O(事件数)，不再有「事件 × 父件」内循环。
    /// </summary>
    internal static List<SupplyEvent> AvailableAfterOthers(
        SupplyLedgerIndex index,
        string childKey,
        string parentKey,
        IReadOnlyList<SupplyEvent> timeline)
    {
        var available = new List<SupplyEvent>(timeline.Count);
        var mine = index.ForChild(childKey);

        foreach (var supply in timeline)
        {
            var total = index.SourceTotal(childKey, supply.SourceId);
            var own = mine.TryGetValue((parentKey, supply.SourceId), out var q) ? q : 0m;
            var left = supply.Qty - (total - own);
            if (left > 0m) available.Add(new SupplyEvent(supply.At, left, supply.SourceId));
        }

        return available;
    }

    /// <summary>
    /// 一条边「本次要判的量」——P5 齐套判定与失败诊断**必须用同一份公式**，
    /// 否则报文里写的 required 与实际判定用的不是一个数（那正是 999726 报文误导的同类问题）。
    ///
    /// <para>语义（沿用 0号位 v2.23 §2.2）：父件本次只合法承接了部分量时，只要求这部分齐套；
    /// 但**已提交量为 0 时退回整条边必要量**（无预留可依据，只能按全量保守判）。</para>
    /// </summary>
    internal static decimal RequiredQtyForEdge(decimal edgeRequiredQty, decimal landedRequired)
        // 0号位 v2.24 §2.2 / v2.29 §2.4：有合法已落份额 ⇒ 按它（边需求封顶）；
        //   **拿不到 landed ⇒ 整条边需求** —— 不得再拿台账已提交量把它调小
        //   （v2.29 §2.4 点名旧式 `edgeCommitted>0 && edgeCommitted<RequiredQty ? edgeCommitted : RequiredQty`
        //    是「账上记多少就算多少」的镜像，并要求核「未取得 landed 的回退」）。
        => landedRequired > 0m
            ? (landedRequired > edgeRequiredQty ? edgeRequiredQty : landedRequired)
            : edgeRequiredQty;

    /// <summary>在可用供给序列上求「累计首次 ≥ <paramref name="required"/>」的时点；凑不够返回 <c>null</c>。</summary>
    internal static DateTime? EarliestReach(IReadOnlyList<SupplyEvent> available, decimal required)
    {
        if (required <= 0m) return available.Count > 0 ? available[0].At : (DateTime?)null;

        decimal cumulative = 0m;
        foreach (var supply in available)
        {
            cumulative += supply.Qty;
            if (cumulative >= required) return supply.At;
        }
        return null;
    }

    /// <summary>
    /// **候选覆盖层原型（v2.21 §3.2）**：在**同一本账**内撤销某个后序父件已提交的共享份额，
    /// 并按业务顺序重放其余已提交父件的逐来源扣量。仅供隔离原型/反例使用，**不接生产 P4**；
    /// 调用方必须在候选失败时自行恢复调用前的三本账（`SharedSupplyCommittedByEdge` /
    /// `SharedSupplyConsumedQty` / `SharedSupplyConsumedBySource`）。
    ///
    /// <para>本方法**不**改 Task、占用、时间线、PI/Stage 量或任何其它状态；只回答
    /// 「若释放 B，账面上 A/B 能各自提交多少」。是否合法释放由上层业务规则裁决。</para>
    /// </summary>
    internal static bool TryReleaseCommittedParent(
        DomainSolveRequest request,
        ConstraintContext constraints,
        string parentKey,
        IReadOnlyList<FinalTaskDraft> currentTasks,
        out Dictionary<string, decimal> releasedByChild,
        out string failure)
    {
        releasedByChild = new Dictionary<string, decimal>(StringComparer.Ordinal);
        failure = string.Empty;

        var children = constraints.CrossMaterialEdges
            .Where(kv => string.Equals(kv.Key.Parent, parentKey, StringComparison.Ordinal))
            .Select(kv => kv.Key.Child)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (children.Count == 0)
        {
            failure = "NO_EDGES";
            return false;
        }

        var release = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var child in children)
        {
            if (constraints.SharedSupplyCommittedByEdge.TryGetValue((parentKey, child), out var qty) && qty > 0m)
            {
                release[child] = qty;
            }
        }
        if (release.Count == 0)
        {
            failure = "NO_COMMITTED";
            return false;
        }

        // ── 0号位 v2.23 §3.1：**只按被释放父件的真实逐来源足迹撤销** ──
        //   旧实现按 DemandSequence 重放全部父件、再用 `AllocateRange(timeline, skip, qty)` 反推
        //   被释放父件「应该」占哪些来源，最后又从总来源账减去这个**推导量**，而逐父明细却按真实足迹整片删
        //   ⇒ 两本账当场分叉（撤 B 扣了 S1 40，A 的明细仍记 S1 40，三本合计还都是 40，校验抓不住）。
        //   现在：只认 `SharedSupplyCommittedByParentSource` 里的真实足迹，逐键校验
        //   「完整 / 非负 / 等于逐父边提交量 / 不超总账记录 / 来源仍在当前 timeline」，
        //   任何一条不满足 ⇒ 整体拒绝并保持基线不变（不按历史重算，不用 `max(0)` 吞差）。
        var releaseFootprint = new Dictionary<(string ChildKey, string SourceId), decimal>();
        foreach (var kv in release)
        {
            var child = kv.Key;
            var releasedQty = kv.Value;

            var footprint = constraints.SharedSupplyCommittedByParentSource
                .Where(x => string.Equals(x.Key.Parent, parentKey, StringComparison.Ordinal)
                            && string.Equals(x.Key.Child, child, StringComparison.Ordinal)
                            && x.Value != 0m)
                .ToList();

            if (footprint.Count == 0)
            {
                failure = "SOURCE_FOOTPRINT_MISSING:" + child;
                return false;
            }

            if (footprint.Any(x => x.Value < 0m))
            {
                failure = "SOURCE_FOOTPRINT_NEGATIVE:" + child;
                return false;
            }

            var footprintSum = footprint.Sum(x => x.Value);
            if (Math.Abs(footprintSum - releasedQty) > 0.0001m)
            {
                failure = $"SOURCE_FOOTPRINT_MISMATCH:{child}({footprintSum}/{releasedQty})";
                return false;
            }

            var liveSources = new HashSet<string>(
                // 2026-12-09（独立审查 LOW）：与判定路径同源 —— 不传 constraints 会少掉
                //   「必要 Stage 无工序 ⇒ 前段产出 + 适用 LT」那批 TASK 事件，
                //   使本父足迹引用的 `TASK:<fallback batch>` 被判 SOURCE_NOT_LIVE 而拒绝释放。
                BuildTimelineForDemand(request, currentTasks, child, constraints).Select(e => e.SourceId),
                StringComparer.Ordinal);

            foreach (var row in footprint)
            {
                var recorded = constraints.SharedSupplyConsumedBySource
                    .GetValueOrDefault((child, row.Key.SourceId));
                if (recorded + 0.0001m < row.Value)
                {
                    failure = $"SOURCE_LEDGER_UNDERFLOW:{child}/{row.Key.SourceId}({recorded}/{row.Value})";
                    return false;
                }
                if (!liveSources.Contains(row.Key.SourceId))
                {
                    failure = $"SOURCE_NOT_LIVE:{child}/{row.Key.SourceId}";
                    return false;
                }

                var key = (child, row.Key.SourceId);
                releaseFootprint[key] = releaseFootprint.GetValueOrDefault(key) + row.Value;
            }
        }

        // 全部校验通过后才动账（失败时上面已 return，任何一本账都没被改过）。
        foreach (var kv in releaseFootprint)
        {
            var current = constraints.SharedSupplyConsumedBySource.GetValueOrDefault(kv.Key);
            var left = current - kv.Value;
            if (left > 0m) constraints.SharedSupplyConsumedBySource[kv.Key] = left;
            else constraints.SharedSupplyConsumedBySource.Remove(kv.Key);
        }

        // v2.22 §2.1：逐父 + 逐来源账同点撤销 —— 被释放父件在该子件上的全部来源足迹清空。
        foreach (var child in release.Keys)
        {
            var stale = constraints.SharedSupplyCommittedByParentSource
                .Where(kv => string.Equals(kv.Key.Parent, parentKey, StringComparison.Ordinal)
                             && string.Equals(kv.Key.Child, child, StringComparison.Ordinal))
                .Select(kv => kv.Key)
                .ToList();
            foreach (var key in stale) constraints.SharedSupplyCommittedByParentSource.Remove(key);
        }

        foreach (var kv in release)
        {
            constraints.SharedSupplyCommittedByEdge.Remove((parentKey, kv.Key));
            var current = constraints.SharedSupplyConsumedQty.GetValueOrDefault(kv.Key);
            var left = current - kv.Value;
            if (left > 0m) constraints.SharedSupplyConsumedQty[kv.Key] = left;
            else constraints.SharedSupplyConsumedQty.Remove(kv.Key);
            releasedByChild[kv.Key] = kv.Value;
        }

        return true;
    }

    /// <summary>
    /// **按量部分释放**（0号位 v1.47 §3「真实物理移动/拆合」与 `:3191`「B 合法拆 20」）。
    ///
    /// <para>与 <see cref="TryReleaseCommittedParent"/> 用**同一套足迹校验**（有足迹 / 非负 /
    /// 足迹合计等于逐父边提交量 / 不超总账 / 来源仍在当前 timeline），差别只在
    /// **按量取足迹**而不是整片删：只撤走被释放父件在指定子件上的**指定量**，其余仍留在其名下。</para>
    ///
    /// <para>取足迹顺序 = **供给事件时间序**（`BuildTimelineForDemand` 的顺序），先到先撤；
    /// 同一时点内按来源键定序 ⇒ 结果确定，不依赖字典枚举顺序。</para>
    ///
    /// <para>⚠ 本方法**只动账**。真实数量拆分（Task 40 → 20 + 20）要连带重算工时、
    /// Stage 批量、下游份额，属**生产数量链**，不在本方法内。调用方拿不到该链时必须拒绝提交
    /// （见 `K06CrossParentReleasePrototype` 的 SPLIT 分支），不得只改账不改量。</para>
    /// </summary>
    internal static bool TryReleaseCommittedParentPartial(
        DomainSolveRequest request,
        ConstraintContext constraints,
        string parentKey,
        IReadOnlyList<FinalTaskDraft> currentTasks,
        IReadOnlyDictionary<string, decimal> releaseByChild,
        out Dictionary<string, decimal> releasedByChild,
        out string failure)
    {
        releasedByChild = new Dictionary<string, decimal>(StringComparer.Ordinal);
        failure = string.Empty;

        if (releaseByChild is null || releaseByChild.Count == 0)
        {
            failure = "NO_RELEASE_QTY";
            return false;
        }

        // 先全量校验并算出「撤哪些来源的多少」，任何一条不满足就整体拒绝（此时一本账都没动）。
        var takings = new Dictionary<(string Child, string Source), decimal>();

        foreach (var kv in releaseByChild)
        {
            var child = kv.Key;
            var want = kv.Value;

            if (want <= 0m)
            {
                failure = "RELEASE_QTY_NOT_POSITIVE:" + child;
                return false;
            }

            if (!constraints.SharedSupplyCommittedByEdge.TryGetValue((parentKey, child), out var committed)
                || committed <= 0m)
            {
                failure = "NO_COMMITTED:" + child;
                return false;
            }

            if (want > committed + 0.0001m)
            {
                failure = $"RELEASE_EXCEEDS_COMMITTED:{child}({want}/{committed})";
                return false;
            }

            var footprint = constraints.SharedSupplyCommittedByParentSource
                .Where(x => string.Equals(x.Key.Parent, parentKey, StringComparison.Ordinal)
                            && string.Equals(x.Key.Child, child, StringComparison.Ordinal)
                            && x.Value != 0m)
                .ToList();

            if (footprint.Count == 0)
            {
                failure = "SOURCE_FOOTPRINT_MISSING:" + child;
                return false;
            }

            if (footprint.Any(x => x.Value < 0m))
            {
                failure = "SOURCE_FOOTPRINT_NEGATIVE:" + child;
                return false;
            }

            var footprintSum = footprint.Sum(x => x.Value);
            if (Math.Abs(footprintSum - committed) > 0.0001m)
            {
                failure = $"SOURCE_FOOTPRINT_MISMATCH:{child}({footprintSum}/{committed})";
                return false;
            }

            // 2026-12-09：与判定路径同源（传 constraints），不传会少掉「必要 Stage 无工序 ⇒ 前段产出 + 适用 LT」
            //   那批 TASK 事件，使真实足迹被判 SOURCE_NOT_LIVE。
            var timeline = BuildTimelineForDemand(request, currentTasks, child, constraints);

            var order = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = 0; i < timeline.Count; i++)
            {
                if (!order.ContainsKey(timeline[i].SourceId)) order[timeline[i].SourceId] = i;
            }

            var liveSources = new HashSet<string>(timeline.Select(e => e.SourceId), StringComparer.Ordinal);

            var ordered = footprint
                .OrderBy(x => order.TryGetValue(x.Key.SourceId, out var idx) ? idx : int.MaxValue)
                .ThenBy(x => x.Key.SourceId, StringComparer.Ordinal)
                .ToList();

            var remaining = want;
            foreach (var row in ordered)
            {
                if (remaining <= 0m) break;

                var recorded = constraints.SharedSupplyConsumedBySource
                    .GetValueOrDefault((child, row.Key.SourceId));
                if (recorded + 0.0001m < row.Value)
                {
                    failure = $"SOURCE_LEDGER_UNDERFLOW:{child}/{row.Key.SourceId}({recorded}/{row.Value})";
                    return false;
                }

                if (!liveSources.Contains(row.Key.SourceId))
                {
                    failure = $"SOURCE_NOT_LIVE:{child}/{row.Key.SourceId}";
                    return false;
                }

                var take = row.Value < remaining ? row.Value : remaining;
                remaining -= take;

                var key = (child, row.Key.SourceId);
                takings[key] = takings.GetValueOrDefault(key) + take;
            }

            if (remaining > 0.0001m)
            {
                failure = $"RELEASE_UNSATISFIED:{child}({remaining})";
                return false;
            }

            releasedByChild[child] = want;
        }

        // ── 全部校验通过后才动账 ──
        foreach (var kv in takings)
        {
            var current = constraints.SharedSupplyConsumedBySource.GetValueOrDefault(kv.Key);
            var left = current - kv.Value;
            if (left > 0m) constraints.SharedSupplyConsumedBySource[kv.Key] = left;
            else constraints.SharedSupplyConsumedBySource.Remove(kv.Key);

            var parentSourceKey = (parentKey, kv.Key.Child, kv.Key.Source);
            var leftParent = constraints.SharedSupplyCommittedByParentSource.GetValueOrDefault(parentSourceKey) - kv.Value;
            if (leftParent > 0m) constraints.SharedSupplyCommittedByParentSource[parentSourceKey] = leftParent;
            else constraints.SharedSupplyCommittedByParentSource.Remove(parentSourceKey);
        }

        foreach (var kv in releasedByChild)
        {
            var edgeKey = (parentKey, kv.Key);
            var leftEdge = constraints.SharedSupplyCommittedByEdge.GetValueOrDefault(edgeKey) - kv.Value;
            if (leftEdge > 0m) constraints.SharedSupplyCommittedByEdge[edgeKey] = leftEdge;
            else constraints.SharedSupplyCommittedByEdge.Remove(edgeKey);

            var leftConsumed = constraints.SharedSupplyConsumedQty.GetValueOrDefault(kv.Key) - kv.Value;
            if (leftConsumed > 0m) constraints.SharedSupplyConsumedQty[kv.Key] = leftConsumed;
            else constraints.SharedSupplyConsumedQty.Remove(kv.Key);
        }

        return true;
    }

    /// <summary>
    /// 按父件顺序计算齐套时点。
    /// </summary>
    /// <param name="parentsInOrder">父件必要量（**顺序即消费顺序**；合成夹具可明确 A 优先）。</param>
    /// <param name="timeline"><see cref="BuildTimeline"/> 的结果。</param>
    internal static bool TryComputeReadyTimes(
        IReadOnlyList<ParentNeed> parentsInOrder,
        IReadOnlyList<SupplyEvent> timeline,
        out Dictionary<string, DateTime> readyAt,
        out IReadOnlyList<SupplyLedgerRow> ledger,
        out IReadOnlyList<string> failures)
    {
        readyAt = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        var failing = new List<string>();

        decimal cumulative = 0m;
        var eventIndex = 0;

        decimal prefixRequired = 0m;
        foreach (var parent in parentsInOrder)
        {
            prefixRequired += parent.RequiredQty;

            while (eventIndex < timeline.Count && cumulative < prefixRequired)
            {
                cumulative += timeline[eventIndex].Qty;
                eventIndex++;
            }

            if (cumulative < prefixRequired)
            {
                failing.Add($"{parent.ParentKey}:K06_SHARED_SUPPLY_UNREACHED({cumulative}/{prefixRequired})");
                continue;
            }

            // 齐套时点 = 达到该父件前缀必要量的那个供给事件时点 + 该父件适用 LT。
            var reachedAt = timeline[eventIndex - 1].At;
            readyAt[parent.ParentKey] = reachedAt.AddMinutes((double)parent.LagMinutes);
        }

        // 台账：每个供给事件时点的累计量 + 该时点已齐套的父件（按时间聚合）。
        var rows = new List<SupplyLedgerRow>();
        var readyByTime = readyAt
            .Select(kv => (At: kv.Value, Parent: kv.Key))
            .OrderBy(x => x.At)
            .ThenBy(x => x.Parent, StringComparer.Ordinal)
            .ToList();

        decimal running = 0m;
        var readyCursor = 0;
        foreach (var e in timeline)
        {
            running += e.Qty;
            var readyHere = new List<string>();
            while (readyCursor < readyByTime.Count && readyByTime[readyCursor].At <= e.At)
            {
                readyHere.Add(readyByTime[readyCursor].Parent);
                readyCursor++;
            }
            rows.Add(new SupplyLedgerRow(e.At, running, readyHere));
        }

        ledger = rows;
        failures = failing;
        return failing.Count == 0;
    }
}
