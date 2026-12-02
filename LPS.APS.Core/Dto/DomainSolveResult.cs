namespace LPS.APS.Core.Dto;

/// <summary>
/// 1号位排程结果（纯内存，不含正式 TaskId）。
/// 2号位收到后在统一事务中将 FinalTaskDraft 实例化为正式 [Task]。
/// </summary>
public sealed class DomainSolveResult
{
    public bool Success { get; init; }
    public string? ErrorMessage { get; init; }
    public bool IsRoughCut { get; init; }

    public IReadOnlyList<FinalTaskDraft> FinalTasks { get; init; }
        = Array.Empty<FinalTaskDraft>();

    public IReadOnlyList<AllocationTaskShare> AllocationShares { get; init; }
        = Array.Empty<AllocationTaskShare>();

    public IReadOnlyList<UnscheduledTaskResult> UnscheduledTasks { get; init; }
        = Array.Empty<UnscheduledTaskResult>();

    /// <summary>Task-to-Task 血缘，使用 FinalDraftId 键，由1号位在排程后返回</summary>
    public IReadOnlyList<FinalTaskPeggingDraft> PhysicalPeggingDrafts { get; init; }
        = Array.Empty<FinalTaskPeggingDraft>();

    /// <summary>排程决策解释事实（材料何时到、设备负荷、为何延期等）</summary>
    public IReadOnlyList<ScheduleExplanationFact> ExplanationFacts { get; init; }
        = Array.Empty<ScheduleExplanationFact>();

    /// <summary>
    /// 求解过程追溯记录（非排程结果，仅决策说明）。
    /// 1号位 在求解过程中产出（如 SCOPE_REFERENCE_MISSING / SetupResolution 等），
    /// 2号位 原样落库/透传，不进 ReasonCode 体系（0号位 Q4）。
    /// </summary>
    public IReadOnlyList<SolveTraceNote> SolveTraceNotes { get; init; }
        = Array.Empty<SolveTraceNote>();

    /// <summary>
    /// Demand 级最终完成 / 供给可用时间（0号位 2026-09-29 裁决 §10.2/§10.3、§十四第9项）。
    ///
    /// 【为什么需要】末端无 Routing Stage 的时间（如 BJ_FINAL 完工 4h）**没有对应的真实 Operation Task**，
    ///   故不能由 <see cref="FinalTaskDraft"/> 表达；而 0号位 §9.2 明文**禁止**为此伪造
    ///   假 RoutingOperation / 假 Task.Id / 假 TaskNo / 假 MESWorkOrder。
    ///   ⇒ 该时间必须走本独立列表，**不得混入 <see cref="FinalTasks"/>**。
    ///
    /// 【口径】CompletionTime = 末端真实 Task.End + 其**之后**各无 Routing Stage 的 StageLeadTime 之和。
    ///   整条需求无任何真实 Operation Task 时 = 该 Stage 链自起点起的纯 LeadTime 累计。
    ///
    /// 【纯内存】2号位 消费后自行决定落库/透传形态；**不得**据 <see cref="DemandCompletionFact.StageTimings"/>
    ///   建 Task / TaskNo / MES工单 / Execution Batch。
    ///
    /// 【载体归属（2026-09-29 澄清）】本属性与下面两个类在 `LPS.APS.Core` —— 属 **2号位 辖区**；
    ///   1号位 边界只到 `LPS.APS.Scheduling/**`（不含 Core）⇒ **载体由 2号位 落，值由 1号位 填**。
    ///   1号位 提请件：《无RoutingStage时间出口字段_1号位致2号位_字段载体落码提请_v1.0_20260929》§三。
    /// </summary>
    public IReadOnlyList<DemandCompletionFact> DemandCompletions { get; init; }
        = Array.Empty<DemandCompletionFact>();

    public SolveSummary Summary { get; init; } = new();
}

/// <summary>
/// 1号位排定后的内存草稿（含资源、实际时间、合并拆分后数量）。
/// 仍不是数据库正式 Task。
/// </summary>
public sealed class FinalTaskDraft
{
    public string FinalDraftId { get; init; } = Guid.NewGuid().ToString();
    public string SourceDraftId { get; init; } = string.Empty;
    public int MaterialId { get; init; }
    public int FactoryId { get; init; }
    public string StageCode { get; init; } = string.Empty;
    public string OperationCode { get; init; } = string.Empty;

    /// <summary>
    /// 工序顺序号。DAG 路由（RoutingOperation/RoutingDependency v5.0）已废弃线性 OperationSeq，无客观"顺序号"；
    /// 排程顺序由 RoutingDependency 承载，与本字段无关。默认 0（落库 Task.OperationSeq=0 列兼容），
    /// 1号位可选透传 MES 源工序号，不强制填。
    /// </summary>
    public int OperationSeq { get; init; }
    public string TaskType { get; init; } = "NEW_REQUIREMENT";

    /// <summary>
    /// 是否关键路径（1号位 计算并填值；2号位 只落库，不反推、不二次判定）。
    ///
    /// <para><b>载体依据</b>：冻结 `07 字段说明 v5.1.17 §4.4`，`Task.IsCriticalPath`（BIT，1=关键路径）；
    /// 该表由 1号位 产出、2号位 落库 ⇒ 本字段是 `FinalTaskDraft` 此前**缺失**的透传位。</para>
    ///
    /// <para><b>语义（1号位 2026-11-21 定死并公开）</b>：
    /// `false` = **算过、且在本 PlanVersion/域内不在关键链上**，**不是**「未算」。
    /// 未产出时保持默认 `false`（与既有落库行为一致，零行为变化）。</para>
    /// </summary>
    public bool IsCriticalPath { get; init; }
    /// <summary>
    /// 排定资源（非资源工序 UNCONSTRAINED/WAIT_ONLY 产出的 Task 为 NULL；0号位 2026-09-22 裁决「非资源工序 Task 可有 Operation+Start/End、Resource 为空」）。
    /// </summary>
    public int? ResourceId { get; init; }
    public string ResourceCode { get; init; } = string.Empty;
    public string? RouteCode { get; init; }
    public long? PathId { get; init; }
    public decimal Quantity { get; init; }
    public decimal PlannedProcessQty { get; init; }
    public string UOM { get; init; } = string.Empty;
    public DateTime PlannedStartTime { get; init; }
    public DateTime PlannedEndTime { get; init; }
    public decimal SetupTime { get; init; }

    /// <summary>
    /// 有效加工分钟（1号位 2026-10-26 回执 §一 点名新增的 1→2 出口字段）。
    ///
    /// 【口径】＝标准工时 × 该 draft 的 <see cref="PlannedProcessQty"/> ÷ 产能系数（CapacityFactor）。
    ///   **不含** Setup（单列在 <see cref="SetupTime"/>）、**不含**跨日历中断（中断由评估层按日历算，不落库）。
    ///   是**不变量**：压实、重排、Setup 重解析都不改它。
    ///
    ///   ⚠ 乘数取**该 draft 自己的 <see cref="PlannedProcessQty"/>**（计划加工数量，含计划良率放大）；
    ///   不得套需求级的 `demand.PlannedProcessQty` —— 拆批／合批时 1号位 已把拆后值／合并值
    ///   **写进该 draft 的 `PlannedProcessQty`**（拆批、合批都在 1号位 侧就地改写该 draft 的值），
    ///   故消费侧**不需特判**。⇒ 按符号找（`PlannedProcessQty =` 的赋值点），别按行号跳。
    ///   <see cref="Quantity"/> 是净合格产出（`NetOutputQty`，**不含**良率放大），不可当乘数 —— 拿它算会短一截。
    ///   现役加工时长的五个计算点一律乘 `PlannedProcessQty`（1号位 2026-10-26 回执 §五 逐处列出）。
    ///   **本字段由 1号位 填值，我方只按值使用、不自行推算。**
    ///
    /// 【用途】我方回写 <c>Task.Duration</c> 时的有效加工分量：装「工时」时
    ///   <c>Duration = EffectiveProcessMinutes + SetupTime</c>；若 0号位 裁装「有效加工」则两者同值。
    ///
    /// null ＝ 1号位 未给值。消费侧回落 <c>PlannedEndTime − PlannedStartTime</c> 并**计数**：
    ///   单窗下该值与有效加工碰巧相等，**跨窗 Task 落到回落分支值会偏大** ⇒ 必须被缺值计数抓出，不得静默通过。
    /// </summary>
    public decimal? EffectiveProcessMinutes { get; init; }

    /// <summary>
    /// 工时出口字段（落库 <c>Task.Duration</c>，即冻结 DDL v5.1.8.9 <c>:4323</c> 的既有列、<c>:4337</c> 已 INCLUDE 进查询索引）。
    ///
    /// 【语义】以 1号位 2026-10-26 回执 §一 为准：装<b>工时 ＝ Setup ＋ 加工</b>，不含跨窗中断；
    ///   依据冻结 <c>07 :33</c>「Setup 占设备但不属于有效加工，计划负荷不能代替有效加工评分」。
    ///   **有效加工另由 <see cref="EffectiveProcessMinutes"/> 承载，两者不是一个数（差一个 Setup），不可互相顶替。**
    ///   若 0号位 裁定装「有效加工」，则以 <see cref="EffectiveProcessMinutes"/> 同值写入。
    ///
    /// 【单位】本字段口径＝**分钟**（`EffectiveProcessMinutes + SetupTime`）。
    ///   落库时由 2号位 在持久化处 /60 转为**小时**写入 <c>Task.Duration</c>，以对齐冻结《字段说明》
    ///   v5.1.15 <c>:3696</c>「单位：小时」（v5.1.16 <c>:3703</c> 同文）；读取侧不再二次换算
    ///   （0号位 2026-10-26《XC范围_影子计量与时间单位正式回复 v1.1》§:60）。
    ///
    /// 【现状】本属性在生产代码中**无赋值点、无消费点**（2026-10-26 核实）。
    ///   历史 <c>Task.Duration</c> 一直由我方以墙钟跨度 <c>PlannedEndTime − PlannedStartTime</c> 回写；
    ///   按新语义该算式需连同 <see cref="SetupTime"/> 一并调整（落地顺序见 1号位 2026-10-26 回执 §九）。
    /// </summary>
    public decimal? Duration { get; init; }

    /// <summary>
    /// 换型来源（唯一落库值 = 4 态：INITIAL_SETUP_STATE / EXACT / DEFAULT / SETUP_RULE_MISSING_ZERO_FALLBACK，
    /// 0号位 2026-09-22 裁决替换旧 5 值 EXACT/DEFAULT/SAME_PRODUCT/NONE/INITIAL）。
    /// SetupTime=0 三语义与 SetupTime&gt;0 二语义无法由数值区分，必须显式来源字段，禁止查询层反推。
    /// 2号位 只承载 string + 原样落库，**不做映射**，SetupOutcome→4 态转换在 1号位 SetupOutcomeToSource。
    /// </summary>
    public string? SetupSource { get; init; }

    public int Priority { get; init; }
    public bool IsVirtual { get; init; }

    /// <summary>
    /// 执行批键（《APS_V1_1号位有限产能排程开发实施包 v1.6》§1号位新增/替换实施要求，0号位 2026-10-07 裁决 §六 授权补载体）：
    /// 「`ExecutionBatchDraftKey` 用于把多 Operation FinalTask 归为同一执行批；FinalTask 必须回传真实 RouteCode/PathId
    ///   并原样回传 ContinuationKey」。
    ///
    /// 【口径】同一执行批（同一 Routing 选择结果）下的多个 Operation FinalTask 共享同一 Key。
    ///   **生成权属 1号位**（0号位 2026-10-07 裁决 §七：本项「无前置生产职责」，1号位 今天即可完成）。
    ///   冻结要求「每个 Execution Batch 只允许一条完整 Path」⇒ 同一 Key 下所有 FinalTask 的
    ///   (RouteCode, PathId) 必须一致。
    ///
    /// ⚠ 与既有 <see cref="StageExecutionBatchDraftKey"/> **不是同一字段**（后者是 Stage 级、按 Stage 归并，
    ///   0号位 已明确二者不可互相顶替）。
    /// </summary>
    public string? ExecutionBatchDraftKey { get; init; }

    /// <summary>
    /// 连续份额身份键（原样回传，《APS_V1_1号位有限产能排程开发实施包 v1.6》Q3 + §1号位新增/替换实施要求：
    /// 「FinalTask 必须…原样回传 ContinuationKey」）。
    ///
    /// 【口径】1号位 **不生成、不解析**，从源 <c>LogicalProductionDemand.ContinuationKey</c> **逐字拷贝**。
    ///   null = 源需求无该身份。
    /// </summary>
    public string? ContinuationKey { get; init; }

    public string? StageExecutionBatchDraftKey { get; init; }
    public decimal? StageExecutionBatchQty { get; init; }
    public long? ExistingMESPlanReleaseId { get; init; }
    public long? ExecutionLockId { get; init; }
}

/// <summary>
/// Task-to-Task 物理血缘草稿，使用 FinalDraftId 键（C1修复：替代基于原始DraftId的PhysicalPeggingDraft）
/// P0-13修复：补充DependencyType和LagTime语义
/// </summary>
public sealed class FinalTaskPeggingDraft
{
    public string UpstreamFinalDraftId { get; init; } = string.Empty;
    public string DownstreamFinalDraftId { get; init; } = string.Empty;
    public int UpstreamMaterialId { get; init; }
    public int DownstreamMaterialId { get; init; }
    public decimal Quantity { get; init; }
    public string UOM { get; init; } = string.Empty;
    public int InheritedPriority { get; init; }

    /// <summary>
    /// 依赖类型：ES=结束-开始（默认）, SS=开始-开始, FF=结束-结束
    /// V1先只实现ES
    /// </summary>
    public string DependencyType { get; init; } = "ES";

    /// <summary>
    /// 延迟时间（分钟，0=紧跟前驱完成）
    /// </summary>
    public decimal LagTime { get; init; }
}

/// <summary>
/// AllocationSequence 在最终 Task 中的数量份额（供2号位写物理 Pegging 用）
/// </summary>
public sealed class AllocationTaskShare
{
    public string FinalDraftId { get; init; } = string.Empty;
    public long AllocationSequence { get; init; }
    public decimal ComponentQty { get; init; }
}

public sealed class UnscheduledTaskResult
{
    /// <summary>
    /// 需求键。**值域是 `LogicalDemandKey`，不是 `FinalDraftId`** ——
    /// 由 Solver 在 `PhaseFiveCompression.ReportUnscheduled` 处原样回传，
    /// 消费侧必须按需求键域 join（`PeggingOrchestrator` 据此反查 `NetOutputQty`）。
    /// </summary>
    public string DraftId { get; init; } = string.Empty;

    /// <summary>未排原因码。</summary>
    public string Reason { get; init; } = string.Empty;

    /// <summary>
    /// 该需求的未排量 U（＝ `NetOutputQty` − 已落定份额之和，≥ 0）。
    ///
    /// 【为什么在 Solver 出口给数量】部分落定时「已排量可交、未排量只有键没有量」，
    /// 下游只能按「完全未排」去猜，与「未排 200 可追溯」的基线要求不符。
    /// 与 `PeggingOrchestrator` 侧同名同义，供 Allocation 级三量对账 `Σ ShareQty + Σ U = Σ Q`。
    /// 未填写时按 0 处理（未排量不进份额、不造伪 Task）。
    /// </summary>
    public decimal UnscheduledQty { get; init; }
}

/// <summary>
/// 排程决策解释事实（材料何时到、设备负荷、为何延期等）
/// 1号位必须返回真正原因，不能只给时间结果
/// </summary>
public sealed class ScheduleExplanationFact
{
    public string FinalDraftId { get; init; } = string.Empty;
    public string ObjectType { get; init; } = string.Empty;
    public long? OrderId { get; init; }
    public int? ResourceId { get; init; }
    public string? StageCode { get; init; }
    public string ReasonCode { get; init; } = string.Empty;
    public string? Severity { get; init; }
    public decimal? ImpactHours { get; init; }
    public string? EvidenceJson { get; init; }
}

/// <summary>
/// 求解过程追溯记录（非排程结果，仅决策说明）。
/// 1号位 产出载体，用于承载 SCOPE_REFERENCE_MISSING / SetupResolution / 目标未达 等求解过程决策上下文。
/// 不进 ReasonCode 体系（0号位 Q4 裁决）。
/// </summary>
public sealed class SolveTraceNote
{
    /// <summary>追溯键（如 LogicalDemandKey / DraftId / 资源Id）</summary>
    public string Key { get; init; } = string.Empty;
    /// <summary>原因码（如 SCOPE_REFERENCE_MISSING / TARGET_MISSED / SETUP_RESOLUTION）</summary>
    public string ReasonCode { get; init; } = string.Empty;
    /// <summary>可读说明</summary>
    public string? Message { get; init; }
    /// <summary>级别：Info / Warning / Error</summary>
    public string Level { get; init; } = "Info";
}

public sealed class SolveSummary
{
    public int TotalDrafts { get; init; }
    public int ScheduledCount { get; init; }
    public int UnscheduledCount { get; init; }
    public long ElapsedMs { get; init; }
    public int IssueCount { get; init; }
    public bool UsedRoughCut { get; init; }
}

/// <summary>
/// 一个 Demand 的最终时间事实（0号位 2026-09-29 裁决 §10.2/§10.3）。
/// 与 <see cref="AllocationTaskShare"/> 的区别：Share 是**数量份额**（落真实末端 Task），
/// 本类是**时间结果**（可含无 Routing Stage 的纯时间，无对应 Task）。
///
/// 【载体归属】本类在 `LPS.APS.Core` = **2号位 辖区**（1号位 边界不含 Core）⇒ 2号位 落载体、1号位 填值。
/// </summary>
public sealed class DemandCompletionFact
{
    public string LogicalDemandKey { get; init; } = string.Empty;
    public int MaterialId { get; init; }
    public long AllocationSequence { get; init; }

    /// <summary>供给阈值 Stage（`LogicalProductionDemand.RequiredStageCode`）；无阈值语义时为 null。</summary>
    public string? RequiredStageCode { get; init; }

    /// <summary>
    /// 最终完成时间 = 末端真实 Task.End + 其**之后**各无 Routing Stage 的 LeadTime 之和。
    /// 整条需求无任何真实 Operation Task 时 = 该 Stage 链自起点起的纯 LeadTime 累计。
    /// </summary>
    public DateTime CompletionTime { get; init; }

    /// <summary>供给可用时间。V1 与 <see cref="CompletionTime"/> 同值（已对齐）。</summary>
    public DateTime AvailableTime { get; init; }

    /// <summary>
    /// **完成时间是否可信**（G-3，1号位 2026-10-25 核证回执 §五 点名；Core 契约）。
    ///
    /// 三态：
    ///   · `null` = 未标注 ⇒ **按现状**（向后兼容，旧载荷/未适配生产者一律落此支）；
    ///   · `true`  = 时间由真实事实推出，可作承诺与供给可用时间；
    ///   · `false` = **时间不可信**（缺 LT / 缺合法 WORK 窗口）⇒ 消费侧**不得**把它当承诺、
    ///     不得作为供给可用时间、**不得**据它推下游 `AvailableTime`。
    ///
    /// 【为什么加标注位而不把 `CompletionTime` 改可空】改可空会让所有消费方静默拿到
    ///   `default(DateTime)`（0001-01-01），比现状更糟；`SolveTraceNote` 是自由文本诊断通道，
    ///   不能替代结构化契约（1号位 同件 §五 G-3 理由，我方同意）。
    ///
    /// 【2号位 读侧义务】`false` 的完成时间进入「时间不可信」计数（证据 JSON / 未排口径），
    ///   不进入任何承诺或供给可用时间。
    ///
    /// 【交付状态】2026-10-25 落契约骨架；**1号位 已于 R09-②（2026-10-29 落码）三态转满**：
    ///   `StageTimingNodeBuilder` 逐条求值五条不确定判据（缺 LT／路径未定／无真实依据／无可靠 WORK／无位置），
    ///   命中置 `false`、否则置 `true`，**不再产出 `null`**。`null` 一支自此只服务于旧载荷兼容。
    /// </summary>
    public bool? CompletionTimeCertain { get; init; }

    /// <summary>
    /// 做到 `RequiredStageCode` 为止的完成时间（0号位 §10.3「Demand / RequiredStage」两个口径都给，已对齐）。
    /// `RequiredStageCode` 为 null、或该 Stage 不在本物料 Stage 链中时为 null。
    /// </summary>
    public DateTime? RequiredStageCompletionTime { get; init; }

    /// <summary>
    /// 承载 <see cref="CompletionTime"/> 的**末端真实生产 Task** 的 `FinalDraftId`。
    /// 整条需求无真实 Operation Task 时为 **null**（此时不生成 AllocationTaskShare，符合既有闭合不变式）。
    /// </summary>
    public string? TerminalFinalDraftId { get; init; }

    /// <summary>
    /// 被计入本时间的 Stage 级时间节点（**纯内存，非 Task**，对应 0号位 §9.3 的 `StageTimingNode`）。
    /// </summary>
    public IReadOnlyList<StageTimingSegmentFact> StageTimings { get; init; }
        = Array.Empty<StageTimingSegmentFact>();

    /// <summary>
    /// **结果性质**（0号位 11-29 §3.4「区分实际有限产能结果与估算计划结果」＋ §3.5 分工；
    /// 1号位 11-29 §二 方案 B′）。值域见 <see cref="ResultNatureValues"/>：
    ///   · `FINITE_CAPACITY`    = 真实有限产能排程得出（**默认**；旧载荷与未适配生产者一律落此支）；
    ///   · `OP_AVERAGE_ESTIMATE`= 由**逐未完成 OP 权威剩余量 × 该 OP 有效工时求和**估算；
    ///     `Source=OP_AVERAGE` 仅表示某单 OP 的工时取可比平均，**不是**整条按均值乘总量；
    ///   · `STAGE_LT_FALLBACK`  = 由合法 Stage 提前期兜底。
    ///
    /// 【为什么不扩 `MatchLevel`】两者正交：`MatchLevel` 表达「提前期怎么匹配到的」，
    ///   本列表达「结果是不是有限产能」；扩前者会牵动所有按四值分支的消费点（A34/前端），
    ///   且与 `MISSING` 语义打架（1号位 11-29 §二 理由，我方同意）。
    ///
    /// 【必守】估算结果**不得**按 `FINITE_CAPACITY` 展示、不得冒充确定性交期；
    ///   载体内核：`Core` = 2号位 辖区 ⇒ 2号位 落载体、1号位 填值。
    /// </summary>
    public string ResultNature { get; init; } = ResultNatureValues.FiniteCapacity;

    /// <summary>
    /// **没有产段的 Stage 及原因**（1号位 2026-12-02 回执 §三.2 点名新增）。
    ///
    /// 【为什么必须有】推进失败时 `StageTimingNodeBuilder` 直接跳过该段（不产段、不推游标），
    ///   所以失败的 Stage 在 <see cref="StageTimings"/> 里**永远看不见**。
    ///   ⇒ **段数组里没有某 Stage ≠ 该 Stage 没发生**；失败段只出现在这里，下游不得把「没时间」读成「没需求」。
    /// `Reason` 取值见 <see cref="UntimedStageReasons"/>。
    /// </summary>
    public IReadOnlyList<UntimedStageFact> UntimedStages { get; init; }
        = Array.Empty<UntimedStageFact>();
}

/// <summary>一个「没有产段」的 Stage 及原因。</summary>
public sealed class UntimedStageFact
{
    public string StageCode { get; init; } = string.Empty;

    /// <summary>取值见 <see cref="UntimedStageReasons"/>。</summary>
    public string Reason { get; init; } = string.Empty;
}

/// <summary>
/// <see cref="UntimedStageFact.Reason"/> 值域（**5 值**，与 1号位 代码出口逐一对齐；
/// 1号位 2026-12-02 回执 §三.2 指出我方初版缺 1 个、且 1 个同名不同义）。
///
/// 【同名不同义必须分清】`STAGE_FACTORY_UNKNOWN` ＝ **当前 Stage 执行厂取不到**（该段不产段、不推游标）；
///   而「交接规则命中但厂未证」（`HANDOFF_FACTORY_UNVERIFIED`）**段照常产出**、只是该次等待未应用，
///   落在 <see cref="StageUntrustedReason.HandoffFactoryUnverified"/>，**不混用这两个名字**。
/// </summary>
public static class UntimedStageReasons
{
    /// <summary>三级 LT 全不中（该 Stage 仍按 3 天兜底参与时间，但本段不产段——1号位 出口如此）。</summary>
    public const string StageLeadTimeMissing = "STAGE_LEADTIME_MISSING";

    /// <summary>取不到生产部门（非 LT-only 阶段）。</summary>
    public const string MissingDepartmentContext = "MISSING_DEPARTMENT_CONTEXT";

    /// <summary>(厂, 部门) 无任何 WORK 窗口。</summary>
    public const string NoWorkWindow = "NO_WORK_WINDOW";

    /// <summary>窗口总时长不足以消耗该 Stage 的有效小时。</summary>
    public const string InsufficientWork = "INSUFFICIENT_WORK";

    /// <summary>**当前 Stage 执行厂取不到**（≠ 交接规则厂未证）。</summary>
    public const string StageFactoryUnknown = "STAGE_FACTORY_UNKNOWN";
}

/// <summary>
/// <see cref="DemandCompletionFact.ResultNature"/> 的值域常量（禁止魔法字符串）。
/// </summary>
public static class ResultNatureValues
{
    /// <summary>真实有限产能排程结果（默认）。</summary>
    public const string FiniteCapacity = "FINITE_CAPACITY";

    /// <summary>同物料同 Stage 有效 OP 平均标准工时估算结果。</summary>
    public const string OpAverageEstimate = "OP_AVERAGE_ESTIMATE";

    /// <summary>合法 Stage 提前期兜底结果。</summary>
    public const string StageLtFallback = "STAGE_LT_FALLBACK";
}

/// <summary>
/// 一段 Stage 级时间（0号位 2026-09-29 裁决 §9.3 的 `StageTimingNode`）。
/// **显式标记 <see cref="NodeType"/>，避免日后被误持久化为真实 Operation Task。**
/// </summary>
public sealed class StageTimingSegmentFact
{
    /// <summary>
    /// 恒为 `"STAGE_TIMING"`（0号位 §9.3 建议的显式标记；**2号位 写库口的判据** ——
    /// §9.2 禁止把无 Routing Stage 伪装成真实 Task，2号位 在 `INSERT INTO [Task]` 前据此拒绝）。
    /// </summary>
    public string NodeType { get; init; } = "STAGE_TIMING";

    public string StageCode { get; init; } = string.Empty;

    /// <summary>本段占用的提前期（小时）。</summary>
    public decimal LeadTimeHours { get; init; }

    /// <summary>
    /// 命中层级（审计用）。**V1 合法值域 = 恰好 4 个**（与 <see cref="StageLeadTimeFact.MatchLevel"/> 同一契约）：
    /// `DEPT_EXACT` / `FACTORY_STAGE_DEFAULT` / `GLOBAL_STAGE_DEFAULT` / `STAGE_LEADTIME_MISSING`。
    /// 4 个之外的值（含旧名 `MATERIAL` / `FAMILY`）⇒ **契约违例**。
    /// </summary>
    public string MatchLevel { get; init; } = string.Empty;

    public DateTime StartTime { get; init; }
    public DateTime EndTime { get; init; }

    // ────────────── 2026-12-02 起：A34 段字段（0号位 11-24 v1.2 §3.1／G4 07 §A34；
    //   填值方＝1号位，载体在 Core 由 2号位 加，双方已确认口径）──────────────

    /// <summary>
    /// **本段适用量**（投入侧，等于该 Stage 的 `StageProcessQuantities.PlannedProcessQty`，**含良率放大**）。
    /// `null` ＝ 该 (需求, Stage) 无逐 Stage 加工量（合法缺行），**不填 0 冒充**。
    /// ⚠ 与 A34 主表 `DemandNetQty`（净量）**不是同一口径**：不得相加、不得当份额账。
    /// </summary>
    public decimal? ApplicableInputQty { get; init; }

    /// <summary>
    /// **本段是否可信**（1号位 填）。新 Run 恒 `true`/`false`，`false` 时原因见 <see cref="UntrustedReason"/>；
    /// `null` 仅用于旧载荷/未适配。
    /// </summary>
    public bool? IsTrusted { get; init; }

    /// <summary>本段不可信的原因（`IsTrusted=true` 时为 null）。取值见 <see cref="StageUntrustedReason"/>。</summary>
    public string? UntrustedReason { get; init; }

    /// <summary>日历证据：本段实际占用的是哪一级、哪个厂/部门的哪些 WORK 片。</summary>
    public StageCalendarEvidence? CalendarEvidence { get; init; }

    /// <summary>LT 来源参数行 Id（原样透传 `StageLeadTimeFact.SourceRowId`；未命中为 null）。</summary>
    public long? SourceLeadTimeRowId { get; init; }

    /// <summary>交接等待命中证据；未命中为 null（**不填 0**，避免与「0 分钟」混淆）。</summary>
    public StageHandoffWaitEvidence? HandoffWait { get; init; }
}

/// <summary>
/// <see cref="StageCalendarEvidence.Level"/> 的合法取值（1号位 2026-12-02 回执 §三.4 点名：
/// 原先是其 `StageTimingNodeBuilder` 私有 const，双方各自写字面会漂移）。
/// 值不变，只是把字面收到 Core 一处。
/// </summary>
public static class StageCalendarEvidenceLevels
{
    /// <summary>厂级窗口（DepartmentId 为 null）。</summary>
    public const string FactoryLevel = "FACTORY_LEVEL";

    /// <summary>部门级窗口。</summary>
    public const string DepartmentLevel = "DEPARTMENT_LEVEL";
}

/// <summary>段级日历证据（1号位 2026-12-02 回执 §二.3 采纳列表形态）。</summary>
public sealed class StageCalendarEvidence
{
    /// <summary>`FACTORY_LEVEL`（厂级，DepartmentId=null）／`DEPARTMENT_LEVEL`。</summary>
    public string Level { get; init; } = string.Empty;

    public int FactoryId { get; init; }

    public int? DepartmentId { get; init; }

    /// <summary>本段实际消耗的 WORK 片（按时间升序）。</summary>
    public IReadOnlyList<StageCalendarSegment> Segments { get; init; } = Array.Empty<StageCalendarSegment>();
}

/// <summary>
/// 一片实际消耗的 WORK 窗口。
/// <see cref="Hours"/> ＝ **本段在该窗口实际消耗的小时**（不是窗口全长），
/// `Start/End` ＝ 本段在该窗口的**实际占用区间**（窗口常被前序消耗一部分）。
/// </summary>
public sealed class StageCalendarSegment
{
    public DateTime Start { get; init; }
    public DateTime End { get; init; }
    public decimal Hours { get; init; }
}

/// <summary>交接等待命中证据（规则键＋分钟＋时基）。</summary>
public sealed class StageHandoffWaitEvidence
{
    public string FactoryCode { get; init; } = string.Empty;
    public string FromStageCode { get; init; } = string.Empty;
    public string ToStageCode { get; init; } = string.Empty;

    /// <summary>本次实际计一次等待的分钟数（**不按数量乘**）。</summary>
    public int WaitMinutes { get; init; }

    /// <summary>`WORK` / `ELAPSED`。</summary>
    public string TimeBasis { get; init; } = string.Empty;
}

/// <summary>段级「不可信原因」取值（1号位 2026-12-02 回执 §三.3 点名）。</summary>
public static class StageUntrustedReason
{
    /// <summary>本段游标建在**已断链**之上（前面某段失败或缺 LT）。</summary>
    public const string CursorBrokenBefore = "CURSOR_BROKEN_BEFORE";

    /// <summary>本段 To 侧**交接规则厂未证**（等待未应用）。</summary>
    public const string HandoffFactoryUnverified = "HANDOFF_FACTORY_UNVERIFIED";
}
