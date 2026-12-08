using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;

namespace LPS.APS.Application.Services;

/// <summary>
/// A34 投影器：把 1号位 出口的 <see cref="DemandCompletionFact"/> ＋ 需求本体，
/// 映射为可落库的 <see cref="DemandStageTimingResultRow"/>。
///
/// <para><b>为什么单独成纯函数</b>：这段决定「某需求哪天能交」落库与否与落成什么，
/// 判错不会编译报错、只会**多写或少写**；埋在带数据库往返的落库大事务里就够不着单测。
/// 抽出后三点可断言：①每需求至多一行（唯一键不撞）；②<see cref="DemandStageTimingResultType"/> 判据只认「有无真实 Task」；
/// ③<see cref="DemandCompletionFact.CompletionTimeCertain"/> 三态**原样透传**，不擅自升降级。</para>
///
/// <para><b>不做的事</b></para>
/// <list type="bullet">
/// <item>不造计划开始时间——1号位 没给 <c>PlanningStartTime</c> 就留 <c>null</c>，**绝不用 GETDATE 补**；</item>
/// <item>不臆造逐 Stage 段——没有段明细就落 <c>null</c>，不写空数组冒充「已产出」；</item>
/// <item>不把 <c>TIMING_ONLY</c> 的量写进任何份额账——它只是时间事实，不是供给、不是承诺。</item>
/// </list>
/// </summary>
public static class DemandStageTimingProjector
{
    /// <summary>投影结果＋被丢弃的计数（显性化，不静默丢）。</summary>
    public sealed class Result
    {
        public IReadOnlyList<DemandStageTimingResultRow> Rows { get; init; }
            = Array.Empty<DemandStageTimingResultRow>();

        /// <summary>有需求、但 1号位 未给对应 <see cref="DemandCompletionFact"/> 的需求数（= 无时间事实）。</summary>
        public int DemandsWithoutFact { get; init; }

        /// <summary>
        /// 有完成时间事实、但**没有任何 Stage 段** ⇒ 不产行（`StageSegmentsJson` 为 NOT NULL，
        /// 且 0号位 要求不得伪造段）。单列计数，避免「少写」被静默忽略。
        /// </summary>
        public int DemandsWithoutSegments { get; init; }

        /// <summary>同一需求键出现多条时间事实 ⇒ 只取首条并计数（正常应为 0）。</summary>
        public int DuplicateFactKeys { get; init; }

        /// <summary>
        /// **无 Task 且未排量已吃满净量**（`净量 − 未排 = 0`）⇒ 本键**不产 `TIMING_ONLY` 行**。
        ///
        /// <para>依据（冻结 07 A34 约束）：`CK_ADSTR_Quantity` 要求 `TimingOnlyQty ≤ DemandNetQty`，
        /// 且 `TIMING_ONLY` **必须正量**；把整量写成 `TimingOnlyQty` 又正是 0号位 明令禁止的
        /// 「把未排改成已计时」。⇒ 该键在行级合同下**无法无损表达**，按冻结原文走异常治理：
        /// 不产行、保留计数与日志，**不宣称该键完整闭合**（其量由 SEF 未排行承载）。</para>
        /// </summary>
        public int TimingOnlyZeroQtyDemands { get; init; }

        /// <summary><c>TASK_WITH_TIMING</c> 行数。</summary>
        public int TaskWithTimingCount => Rows.Count(r => r.ResultType == DemandStageTimingResultType.TaskWithTiming);

        /// <summary><c>TIMING_ONLY</c> 行数。</summary>
        public int TimingOnlyCount => Rows.Count(r => r.ResultType == DemandStageTimingResultType.TimingOnly);

        /// <summary>时间不可信（<c>CompletionTimeCertain == false</c>）行数。</summary>
        public int UncertainCount => Rows.Count(r => r.CompletionTimeCertain == false);

        /// <summary>完成时间未标注（<c>null</c>，旧载荷）行数。</summary>
        public int UnannotatedCount => Rows.Count(r => r.CompletionTimeCertain is null);
    }

    /// <summary>
    /// 投影。
    /// </summary>
    /// <param name="planVersionId">计划版本 Id。</param>
    /// <param name="scheduleRunId"><c>PlanVersion.SourceScheduleRunId</c>。</param>
    /// <param name="domainKey">域键。</param>
    /// <param name="demands">本次提交给 1号位 的逻辑需求（唯一键来源）。</param>
    /// <param name="completions">1号位 出口的需求级时间事实。</param>
    /// <param name="demandKeysWithTask">
    /// **已产出真实 Task 的需求键集合**（<see cref="LogicalProductionDemand.LogicalDemandKey"/>）。
    /// 由调用方按本 Run 已落库的 Task 反查，投影器不自行推断。
    /// </param>
    /// <param name="unscheduledQtyByDemandKey">
    /// **1号位 未排程回执的逐需求未排量**（键 = <see cref="LogicalProductionDemand.LogicalDemandKey"/>）。
    /// 用途：`TimingOnlyQty` 必须按**真实数量**扣减未排，而不是「有段就整条记成计时」——
    /// 0号位 2026-12-02 v1.2 §3.1：`需求净量 = Task 原始份额 + 合法 TimingOnly + 其他合法承接 + 未排`
    /// **互斥守恒**，且明令「不因存在时间段就整量扣除」「不得把未排改成已计时」。
    /// 缺省/null ⇒ 等同全部 U=0（旧调用点行为不变）。
    /// </param>
    /// <param name="inputDigest">可选的输入摘要。</param>
    public static Result Project(
        int planVersionId,
        int scheduleRunId,
        string domainKey,
        IReadOnlyList<LogicalProductionDemand>? demands,
        IReadOnlyList<DemandCompletionFact>? completions,
        IReadOnlySet<string>? demandKeysWithTask = null,
        string? inputDigest = null,
        DateTime? createdAt = null,
        IReadOnlyDictionary<long, long?>? orderCanonicalById = null,
        IReadOnlyDictionary<string, IReadOnlyList<StageSequenceStep>?>? chainByDemandKey = null,
        IReadOnlyDictionary<string, IReadOnlyList<DemandStageChainBinding>>? bindingsByDemandKey = null,
        IReadOnlyDictionary<string, decimal>? unscheduledQtyByDemandKey = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? consumerLpdsByBinding = null,
        IReadOnlyDictionary<string, decimal?>? edgeQtyByBinding = null)
    {
        var rows = new List<DemandStageTimingResultRow>();
        if (demands is null || demands.Count == 0)
            return new Result { Rows = rows };

        // 需求键 → 时间事实（一需求一事实；重复时取首条并计数，不静默覆盖）。
        var factByKey = new Dictionary<string, DemandCompletionFact>(StringComparer.Ordinal);
        var duplicates = 0;
        foreach (var f in completions ?? Array.Empty<DemandCompletionFact>())
        {
            if (string.IsNullOrEmpty(f.LogicalDemandKey)) continue;
            if (!factByKey.TryAdd(f.LogicalDemandKey, f))
                duplicates++;
        }

        // 需求键去重（同一键只落一行，避免撞 UQ_ADSTR_PV_LogicalDemand）。
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var withoutFact = 0;
        var withoutSegments = 0;
        var timingOnlyZeroQty = 0;

        foreach (var d in demands)
        {
            var key = d.LogicalDemandKey;
            if (string.IsNullOrEmpty(key) || !seen.Add(key))
                continue;

            if (!factByKey.TryGetValue(key, out var fact))
            {
                // 没有时间事实 ⇒ **不产行**（不造零时间行冒充「已算」）。
                withoutFact++;
                continue;
            }

            // 2026-11-26 修（0号位 §二十四.3 点出）：`StageSegmentsJson` 实库为 **NOT NULL**，
            //   而本方法原实现在「无 StageTiming 段」时落 `null` ⇒ **真跑会插入失败**。
            //   0号位 口径：「无合法 StageTiming **不伪造结果行**，确有合法结果须合规真实段，
            //   空数组是否适用按既有合同、不随意用空掩盖缺失」。
            //   ⇒ 无段 ⇒ **本需求不产行**（不塞 null、不塞 `[]`），并计数留痕。
            var segmentsJson = BuildStageSegments(fact, key, chainByDemandKey);
            if (segmentsJson is null)
            {
                withoutSegments++;
                continue;
            }

            var hasTask = demandKeysWithTask is not null && demandKeysWithTask.Contains(key);

            // 无真实 Task ⇒ 该需求的量只能落在「合法 TimingOnly / 其他合法承接 / 未排」三桶里；
            // **未排桶的真实量取 1号位 回执**（不是我方对账残差，也不是"有段就整条扣除"）。
            // 有 Task 时 TimingOnlyQty 恒 0（TASK_WITH_TIMING 的合同要求），未排量由 SEF 独立承载。
            var unscheduledQty = 0m;
            if (!hasTask && unscheduledQtyByDemandKey is not null
                && unscheduledQtyByDemandKey.TryGetValue(key, out var u))
            {
                unscheduledQty = u;
            }
            var timingOnlyQty = hasTask ? 0m : Math.Max(d.NetOutputQty - unscheduledQty, 0m);

            // 无 Task 且未排已吃满净量 ⇒ TimingOnlyQty=0；`TIMING_ONLY` 合同要求**正量**，
            // 写成整量又等于「把未排改成已计时」（0号位 明令禁止）⇒ 该键无法在行级合同内无损表达，
            // 按冻结原文走异常治理：不产行、计数留痕，不宣称该键完整闭合（其量由 SEF 未排行承载）。
            if (!hasTask && timingOnlyQty <= 0m)
            {
                timingOnlyZeroQty++;
                continue;
            }

            var resultType = hasTask
                ? DemandStageTimingResultType.TaskWithTiming
                : DemandStageTimingResultType.TimingOnly;

            rows.Add(new DemandStageTimingResultRow
            {
                PlanVersionId        = planVersionId,
                ScheduleRunId        = scheduleRunId,
                DomainKey            = domainKey,
                LogicalDemandKey     = key,
                DemandKey            = string.IsNullOrWhiteSpace(d.DemandKey) ? null : d.DemandKey,
                OrderId              = d.OrderId,
                // OrderCanonicalId 不在需求上（在 [Order] 侧）⇒ 由调用方按 OrderId 富化；查不到就留空，不臆造。
                OrderCanonicalId     = d.OrderId is long oid && orderCanonicalById is not null
                                       && orderCanonicalById.TryGetValue(oid, out var oc) ? oc : null,
                MaterialId           = d.MaterialId,
                DemandFactoryId      = d.FactoryId > 0 ? d.FactoryId : (int?)null,
                ResolvedBOMNO        = string.IsNullOrWhiteSpace(d.BomNo) ? null : d.BomNo!.Trim(),
                RepWorksetId         = d.RepWorksetId,
                StageScopeType       = d.IsRootDemand
                    ? EffectiveStageChainResolver.ScopeRoot
                    : EffectiveStageChainResolver.ScopeEdge,
                DemandNetQty         = d.NetOutputQty,
                // TIMING_ONLY ⇒ 本表时间账覆盖的份额（= 净量 − 1号位 未排量，按真实数量扣减）；
                // TASK_WITH_TIMING ⇒ 份额已由 ATS 承载，此处恒 0。
                TimingOnlyQty        = timingOnlyQty,
                ResultType           = resultType,
                // 1号位 未给需求级计划开始 ⇒ 留 null（禁止用 GETDATE 补）。
                PlanningStartTime    = null,
                PlannedCompletionTime = fact.CompletionTime == default ? null : fact.CompletionTime,
                CompletionTimeCertain = fact.CompletionTimeCertain,
                TimeStatus           = MapTimeStatus(fact.CompletionTimeCertain),
                // 逐 Stage 段：来源 = 1号位 出口的 `DemandCompletionFact.StageTimings`（段级时间）
                //   ＋ 我方链上的 `StageSeq`／执行厂（`StageChainDefinitions`）。
                //   0号位 11-24 裁决 v1.2 §3：该列只承载「Stage 顺序、时间、执行厂与 Calendar 来源」。
                //   **没有任何段时落 null**，不写空数组冒充「已产出」。
                StageSegmentsJson    = segmentsJson,
                InputDigest          = inputDigest,
                EvidenceJson         = BuildEvidence(fact, d, key, bindingsByDemandKey, consumerLpdsByBinding, edgeQtyByBinding),
                CreatedAt            = createdAt ?? DateTime.Now
            });
        }

        return new Result
        {
            Rows = rows,
            DemandsWithoutFact = withoutFact,
            DemandsWithoutSegments = withoutSegments,
            DuplicateFactKeys = duplicates,
            TimingOnlyZeroQtyDemands = timingOnlyZeroQty
        };
    }

    /// <summary>
    /// 三态映射。<c>null</c> ⇒ <see cref="DemandStageTimingTimeStatus.Unknown"/>，
    /// **不得**降级成 <c>UNCERTAIN</c>、也**不得**升级成 <c>CERTAIN</c>。
    /// </summary>
    public static string MapTimeStatus(bool? completionTimeCertain)
        => completionTimeCertain switch
        {
            true  => DemandStageTimingTimeStatus.Calculated,
            false => DemandStageTimingTimeStatus.Uncertain,
            _     => DemandStageTimingTimeStatus.Unavailable
        };

    /// <summary>
    /// 把 1号位 的段级时间与我方链上的顺序／执行厂合成 `StageSegmentsJson`。
    ///
    /// <para>只做**拼装**，不造时间、不重算提前期、不从 Task 反推。</para>
    /// <para>链上找不到该 Stage 时，`StageSeq`／执行厂留 null **并在计数里体现**——
    /// 不猜、不用默认值填。</para>
    /// </summary>
    private static string? BuildStageSegments(
        DemandCompletionFact fact,
        string logicalDemandKey,
        IReadOnlyDictionary<string, IReadOnlyList<StageSequenceStep>?>? chainByDemandKey)
    {
        var timings = fact.StageTimings;
        if (timings is null || timings.Count == 0)
            return null;   // 无段 ⇒ null（不写空数组）

        IReadOnlyList<StageSequenceStep>? chain = null;
        chainByDemandKey?.TryGetValue(logicalDemandKey, out chain);

        var segments = new List<object>(timings.Count);
        foreach (var t in timings)
        {
            StageSequenceStep? step = chain?.FirstOrDefault(s =>
                string.Equals(s.StageCode, t.StageCode, StringComparison.Ordinal));

            segments.Add(new
            {
                StageCode   = t.StageCode,
                // 顺序只从链上取；链上没有就 null，不按到达顺序臆造
                StageSeq    = step?.StageSeq,
                // G4 07 v5.1.18 §A34 段字段点名 `ProductionDepartmentId`（v1.2 §3.1 已列）：链步现成有值，
                //   链上查不到该 Stage 就留 null（OUTS/FINAL 等无部门阶段本就为空，不猜）。
                ProductionDepartmentId = step?.ProductionDepartmentId,
                // 执行厂同理：`StageDict.FactoryCode` → `Factory.Id`
                StageFactoryId   = step?.StageFactoryId,
                StageFactoryCode = step?.StageFactoryCode,
                StartTime   = t.StartTime,
                EndTime     = t.EndTime,
                LeadTimeHours = t.LeadTimeHours,
                // Calendar/LT 命中层级（`DEPT_EXACT`／`FACTORY_STAGE_DEFAULT`／`GLOBAL_STAGE_DEFAULT`／`STAGE_LEADTIME_MISSING`）
                LeadTimeMatchLevel = t.MatchLevel,
                // ── 2026-12-02（0号位 11-24 v1.2 §3.1／G4 07 §A34；1号位 12-02 回执已确认口径）──
                //   适用量＝**投入侧**（含良率放大），与主表 `DemandNetQty`（净量）不同口径，读侧不得相加。
                ApplicableInputQty = t.ApplicableInputQty,
                // 本段是否可信；false 时必须给原因，下游据此区分「段自己不可信」与「前面断了」
                IsTrusted          = t.IsTrusted,
                UntrustedReason    = t.UntrustedReason,
                // G4 字段名 `CalendarEvidenceRef`：实际占用的日历片（列表，一个 Stage 常跨多片）
                CalendarEvidenceRef = t.CalendarEvidence is null ? null : new
                {
                    t.CalendarEvidence.Level,
                    t.CalendarEvidence.FactoryId,
                    t.CalendarEvidence.DepartmentId,
                    Segments = t.CalendarEvidence.Segments.Select(s => new
                    {
                        s.Start, s.End, s.Hours
                    })
                },
                // G4 字段名 `SourceLeadTimeRef`：命中的参数行 Id（未命中为 null）
                SourceLeadTimeRef  = t.SourceLeadTimeRowId,
                // 交接等待命中证据；未命中为 null（不填 0）
                HandoffWait        = t.HandoffWait is null ? null : new
                {
                    t.HandoffWait.FactoryCode,
                    t.HandoffWait.FromStageCode,
                    t.HandoffWait.ToStageCode,
                    t.HandoffWait.WaitMinutes,
                    t.HandoffWait.TimeBasis
                }
            });
        }

        return System.Text.Json.JsonSerializer.Serialize(segments);
    }

    /// <summary>
    /// 证据 JSON。
    ///
    /// <para><b>`BindingRefs` 是 G4 明文要求</b>（07 v5.1.18 §A34／0号位 11-24 裁决 v1.2 §3 逐字）：
    /// 「`EvidenceJson.BindingRefs` 保留 `BindingKey/ParentDemandKey或真实边/Scope/BOMNO/WorksetId/NeedBy/Qty`，
    /// 不得仅凭 JSON 生成第二需求身份。」
    ///   ⇒ 这里逐条**真实边**列（`BindingKey` 已编入父件与边 Workset），**只做引用与追溯**，
    ///     不参与任何身份判定、不复制权威数量。</para>
    ///
    /// <para><b>数量口径（2026-12-04 PM 联合裁决 §55.5）</b>：`Qty` 只承载**真实父边必要量**
    ///   （需求展开时留存的原值），**不**用 `MaterialRequirementLink.RequiredQty`（生产来源承接份额）、
    ///   **不**把 A34 行 `DemandNetQty` 当节点总量；取不到即 `null`（不猜、不填假零）。
    ///   同一条边被分桶切成多片时，`Qty` 只挂在第一条关联上，避免读侧按元素求和重复累计。</para>
    /// </summary>
    /// <summary>
    /// 生成 `BindingRefs` 元素（2026-12-04 PM 联合裁决 §55.4）：
    /// 一条真实边对应多个消费 LPD 时**逐个展开**（保留真实关联，不取首条、不抹成 null）；
    /// `Qty` 只在该边第一条关联上给值，其余为 null（不重复累计边总需量）。
    /// </summary>
    private static IReadOnlyList<object> BuildBindingRefElements(
        string logicalDemandKey,
        IReadOnlyList<DemandStageChainBinding> refs,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? consumerLpdsByBinding,
        IReadOnlyDictionary<string, decimal?>? edgeQtyByBinding,
        LogicalProductionDemand demand)
    {
        const int MaxAssociationsPerBinding = 8;
        var elements = new List<object>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var b in refs)
        {
            var metaKey = BindingMetaKey(logicalDemandKey, b.BindingKey);
            IReadOnlyList<string> lpds =
                consumerLpdsByBinding is not null
                && consumerLpdsByBinding.TryGetValue(metaKey, out var list)
                && list.Count > 0
                    ? list.Take(MaxAssociationsPerBinding).ToList()
                    : new List<string> { string.Empty };   // 无关联：保留一条空关联（现状语义）

            var edgeQty = edgeQtyByBinding is not null
                          && edgeQtyByBinding.TryGetValue(metaKey, out var q)
                ? q
                : null;

            for (var i = 0; i < lpds.Count; i++)
            {
                var lpd = lpds[i];
                var dedupe = b.BindingKey + "\u0001" + lpd;
                if (!seen.Add(dedupe)) continue;

                elements.Add(new
                {
                    b.BindingKey,
                    // 行级父键：多父仍允许 null（不取首条），不变。
                    ParentDemandKey    = b.ParentDemandKey,
                    ParentMaterialCode = b.ParentMaterialCode,
                    // 边级父 LPD：真实、可判定时给值；分桶切片时为该边对应的全部切片键（逐条元素）。
                    ConsumerLogicalDemandKey = lpd.Length == 0 ? null : lpd,
                    Scope              = b.StageScopeType,
                    BOMNO              = b.ResolvedBOMNO,
                    WorksetId          = b.RepWorksetId,
                    NeedBy             = demand.RequiredAvailableTime,
                    // 真实父边必要量：只挂第一条关联，避免读侧按元素求和时重复累计。
                    Qty                = i == 0 ? edgeQty : null,
                    QtySource          = i == 0
                        ? (edgeQty.HasValue ? "EDGE_REQUIRED" : "NOT_PROVIDED")
                        : "EDGE_SLICED_NO_QTY",
                    b.ChainRefId,
                    b.Status
                });
            }
        }

        return elements;
    }

    /// <summary>绑定元数据的复合键：`LogicalDemandKey`＋`BindingKey`（同一边在不同子需求下也必须分开）。</summary>
    internal static string BindingMetaKey(string logicalDemandKey, string bindingKey)
        => logicalDemandKey + "\u0001" + bindingKey;

    private static string BuildEvidence(
        DemandCompletionFact fact,
        LogicalProductionDemand demand,
        string logicalDemandKey,
        IReadOnlyDictionary<string, IReadOnlyList<DemandStageChainBinding>>? bindingsByDemandKey,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? consumerLpdsByBinding = null,
        IReadOnlyDictionary<string, decimal?>? edgeQtyByBinding = null)
    {
        IReadOnlyList<DemandStageChainBinding>? bindings = null;
        bindingsByDemandKey?.TryGetValue(logicalDemandKey, out bindings);

        // 同需求内去重（同键同边重复输入不重复列），并按键定序 —— 保证同输入同输出。
        var refs = (bindings ?? Array.Empty<DemandStageChainBinding>())
            .Where(b => b is not null && !string.IsNullOrEmpty(b.BindingKey))
            .GroupBy(b => b.BindingKey, StringComparer.Ordinal)
            .Select(g => g.First())
            .OrderBy(b => b.BindingKey, StringComparer.Ordinal)
            .ToList();

        var payload = new
        {
            AllocationSequence           = demand.AllocationSequence,
            fact.RequiredStageCode,
            fact.AvailableTime,
            fact.RequiredStageCompletionTime,
            StartStageCode               = demand.StartStageCode,
            RequiredAvailableTime        = demand.RequiredAvailableTime,
            demand.UOM,
            // G4 逐字字段名：BindingRefs
            //   一条绑定（真实边）可能对应**多个**真实消费 LPD（分桶切片）⇒ 逐条展开；
            //   `Qty` 是**源级父边必要量**，只挂在第一条关联上，其余为 null（不重复累计该边总需量）。
            BindingRefs = BuildBindingRefElements(logicalDemandKey, refs, consumerLpdsByBinding, edgeQtyByBinding, demand),
            // 没有产段的 Stage（1号位 12-02 回执 §三.2）：**段数组里没有 ≠ 该 Stage 没发生**。
            //   A34 段数组只承载「有合法时间的段」，失败段只能落这里；数量/原因均不复制权威账。
            UntimedStages = (fact.UntimedStages ?? Array.Empty<UntimedStageFact>())
                .Where(u => u is not null && !string.IsNullOrEmpty(u.StageCode))
                .Select(u => new { u.StageCode, u.Reason })
                .ToList(),
            EdgeCount            = refs.Count,
            // `Qty` 的出处：只在“真实父边必要量”可得时给；不可得即 null，**不再回退需求净量**。
            QtyScope             = refs.Count == 0 ? "NONE"
                                   : (refs.All(r => edgeQtyByBinding is not null
                                                     && edgeQtyByBinding.TryGetValue(BindingMetaKey(logicalDemandKey, r.BindingKey), out var q) && q.HasValue)
                                       ? "EDGE_REQUIRED" : "EDGE_PARTIAL_OR_NOT_PROVIDED"),
            QtyRef               = "真实父边必要需求量（需求展开时留存的原值；非 RequiredQty 承接份额、非需求净量）"
        };
        return System.Text.Json.JsonSerializer.Serialize(payload);
    }
}