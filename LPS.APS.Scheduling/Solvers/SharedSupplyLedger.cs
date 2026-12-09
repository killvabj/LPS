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

                // 本批的**完工时点** = 最晚那道工序的结束。
                var lastTask = batch
                    .Where(t => t is not null)
                    .OrderByDescending(t => t.PlannedEndTime)
                    .FirstOrDefault();

                var at = batch.Max(t => t.PlannedEndTime);
                if (useLeadTimeFallback)
                {
                    // 0号位 v2.28 §一：「实际必要前序」——从**本批最后完工的那道工序所在 Stage**
                    //   推进到必要 Stage。不能随便取 StageCode（同批多 Stage 时顺序不可靠）。
                    var fromStage = lastTask?.StageCode;

                    RoutelessLeadTimePolicy.TryAdvance(
                        request, constraints!, lpd!, fromStage, requiredStageCode, at,
                        out var advancedAt, out var resolved);

                    // ── 链尾兜底（0号位 v2.28 §一「甲」的必要补充）──────────────────
                    //   `BuildRoutelessLeadSteps` 对**链尾那段**（无 ToStageCode）**不登记**
                    //   （PhaseOneConstraintBuilder 循环末注释）。而本例的 `CN_SURF` 正是链尾必经段：
                    //   链 = BJ_MACH(10) → CN_SURF(20)，它在 routelessSet 里但后面没有 Routing 段
                    //   ⇒ 拿不到 leg ⇒ resolved=false ⇒ 若就此放弃，本例仍只会看到 12-10。
                    //   甲 的口径本来就是「以**真实 StageLeadTimeParam**、实际必要前序、适用 WORK 窗口」，
                    //   不依赖「是否登记成 leg」⇒ 这里直接按 (MaterialId, StageCode) 精确命中取 LT。
                    if (!resolved && request is not null)
                    {
                        // ── 缺 LT 判据必须与 `StageTimingNodeBuilder` **同源** ─────────────────────
                        //   0号位 v2.28 §一 逐字：「缺真实LT按**既有 STAGE_LEADTIME_MISSING**及
                        //   原未排/未闭合治理；**未知不得作可消费时间**」。
                        //   「既有」实现的口径（`StageTimingNodeBuilder.BuildCore:509`）：见到
                        //   `MatchLevel == STAGE_LEADTIME_MISSING` ⇒ 该段**不产段、不推游标**，
                        //   只留 Issue（`:185-197` 注释：「不产出时间段、不推进游标，不使用 0 或 72h 臆造时长」）。
                        //   ⚠ 2026-12-09 实测（`PeggingOrchestrator.cs:13416-13423`）：MISSING 行的
                        //     `LeadTimeHours` 是 **72**（3 天兜底），**不是 0**。若这里直接读
                        //     `LeadTimeHours`，等于把 72h 臆造时长当成真实 LT 用 ——
                        //     正是 0号位 2026-10-15 第九轮 §3.1「**不使用 0 或 72h 臆造时间**」禁止的。
                        //   ⇒ 复用 `ResolveLeadTime`（它已封装「4 值合法 ⇒ 透传值；否则回落 MISSING」），
                        //     不另写一份值域判断：两处口径一旦分叉，「排程约束」与「事后描述」就对不上
                        //     （`StageTimingNodeBuilder.MissingLevel:59-61` 的既有告诫）。
                        var tailIndex = new Dictionary<(int MaterialId, string StageCode), StageLeadTimeFact>();
                        foreach (var fact in request.StageLeadTimes)
                        {
                            if (fact is null) continue;
                            if (!string.Equals(fact.StageCode, requiredStageCode, StringComparison.Ordinal)) continue;
                            tailIndex[(fact.MaterialId, fact.StageCode ?? string.Empty)] = fact;
                        }

                        var (hours, tailLevel) = StageTimingNodeBuilder.ResolveLeadTime(
                            tailIndex, lpd!.MaterialId, requiredStageCode!);
                        var tailFact = tailIndex.GetValueOrDefault((lpd!.MaterialId, requiredStageCode!));

                        // MISSING（含值域外的脏层级）⇒ 与「未解析」同判，不产事件。
                        // 负 LT 仍按「不产事件」处理（负值会让时钟倒退，见既有口径：不做符号判断，
                        //   但本函数不作为可消费时间使用）。
                        if (!string.Equals(tailLevel, StageTimingNodeBuilder.MissingLevel, StringComparison.Ordinal)
                            && hours >= 0m)
                        {
                            if (hours <= 0m)
                            {
                                // LT = 0 是合法命中值：时间确定，不需要 WORK 窗口。
                                resolved = true;
                                advancedAt = at;
                            }
                            else if (StageTimingNodeBuilder.TryAdvanceByWorkHours(
                                         request, lpd!, requiredStageCode!, at, hours,
                                         out var tailEnd, out _,
                                         // 2026-12-09 修正（独立审查 MEDIUM）：链尾无工序段正是典型的
                                         //   time-only 段，必须把 `IsLeadTimeOnly` 传下去 —— 它决定走
                                         //   「FACTORY_LEVEL 窗口」还是「查部门上下文再按 DEPARTMENT_LEVEL」。
                                         //   不传 ⇒ 链尾多无部门上下文 ⇒ 直接返回 false ⇒ **不产事件**，
                                         //   正是本修复要解决的洞对 LT>0 静默失效
                                         //   （`StageTimingNodeBuilder.BuildCore:551-557` 是传的，两处必须一致）。
                                         isLeadTimeOnly: tailFact?.IsLeadTimeOnly ?? false,
                                         stageFactoryIdByDemandStage: constraints!.StageFactoryIdByDemandStage))
                            {
                                resolved = true;
                                advancedAt = tailEnd;
                            }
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
    /// 同一 `(Stage, OP)` 内多笔 Task 的**可用量**：按计划时间区间判断是「合法独立片」还是「重复表示」。
    ///
    /// <para>0号位 v2.28 §二 只给了口径（「同 OP 合法独立片可累加，不盲取 max、sum、min」；
    /// 最小反例「同 OP 合法 4+6 与重复记录」），**没给判据**。本方法取：
    /// 时间区间**互不重叠** ⇒ 合法独立片，量累加；**重叠** ⇒ 无法断言是两次独立生产，
    /// 按同一物理片的重复表示处理，簇内取 **max**（100,100 ⇒ 100）。</para>
    ///
    /// <para>区间按 `[PlannedStartTime, PlannedEndTime)` 处理：前一片结束 **≤** 后一片开始即视为
    /// 不重叠（相邻两道不算重复；零时长片同刻开始 ⇒ 视为重叠）。</para>
    ///
    /// <para>⚠ 判据只用 Task 自带的计划区间，不引入路由图；「整道必要 OP 缺失」仍看不出来
    /// （§4.1 同一洞，不在此伪判）。</para>
    /// </summary>
    private static decimal SumNonOverlappingPieces(IEnumerable<FinalTaskDraft> pieces)
    {
        var ordered = pieces
            .Where(p => p is not null)
            .OrderBy(p => p.PlannedStartTime)
            .ThenBy(p => p.PlannedEndTime)
            .ThenBy(p => p.Quantity)
            .ToList();

        if (ordered.Count == 0) return 0m;

        decimal total = 0m;
        DateTime spanStart = ordered[0].PlannedStartTime;
        DateTime spanEnd = ordered[0].PlannedEndTime;
        decimal spanMax = ordered[0].Quantity;

        for (var i = 1; i < ordered.Count; i++)
        {
            var piece = ordered[i];

            // 2026-12-09 修正（独立审查 MEDIUM）：**零时长片必须按「同刻重复」处理**。
            //   [T1,T1) 与 [T1,T1) 若只按 `Start >= spanEnd` 判会各自成簇 ⇒ 100+100=200，
            //   正是本方法要防的「重复表示被累加」；本方法 XML 注释也写的是
            //   「零时长片同刻开始 ⇒ 视为重叠」，此前实现与注释不符。
            var zeroSpanOverlap = spanStart == spanEnd && piece.PlannedStartTime == spanEnd;

            if (piece.PlannedStartTime >= spanEnd && !zeroSpanOverlap)
            {
                // 与前一个簇不重叠 ⇒ 合法独立片：结算上一簇，另起一簇。
                total += spanMax;
                spanStart = piece.PlannedStartTime;
                spanEnd = piece.PlannedEndTime;
                spanMax = piece.Quantity;
                continue;
            }

            // 与当前簇重叠 ⇒ 同一物理片的重复表示：取 max，不累加。
            if (piece.PlannedEndTime > spanEnd) spanEnd = piece.PlannedEndTime;
            if (piece.Quantity > spanMax) spanMax = piece.Quantity;
        }

        return total + spanMax;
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
        var lpd = request.LogicalProductionDemands
            .FirstOrDefault(d => string.Equals(d.LogicalDemandKey, childDemandKey, StringComparison.Ordinal));

        var nonTask = new List<(decimal Quantity, DateTime? AvailableAt, string? SupplyType, string SourceId)>();
        if (lpd is not null && !string.IsNullOrEmpty(lpd.DemandKey))
        {
            var lineageRows = new List<AllocationLineage>();
            foreach (var row in request.AllocationLineage ?? Array.Empty<AllocationLineage>())
            {
                if (row is null) continue;
                if (!string.Equals(row.DemandKey, lpd.DemandKey, StringComparison.Ordinal)) continue;
                lineageRows.Add(row);
            }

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

        var tasks = (scheduledTasks ?? Enumerable.Empty<FinalTaskDraft>())
            .Where(t => t is not null && string.Equals(t.SourceDraftId, childDemandKey, StringComparison.Ordinal))
            .ToList();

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
    internal static decimal RequiredQtyForEdge(decimal edgeCommitted, decimal edgeRequiredQty)
        => edgeCommitted > 0m && edgeCommitted < edgeRequiredQty ? edgeCommitted : edgeRequiredQty;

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
