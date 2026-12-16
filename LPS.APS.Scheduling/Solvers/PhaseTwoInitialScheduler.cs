using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using LPS.APS.Core.Dto;
using LPS.APS.Shared.Models;

namespace LPS.APS.Scheduling.Solvers;

/// <summary>
/// **LT-only 可信可用事件**（0号位 执行函 v2.8 §3 Q11）：时间 + 可信数量。
/// <para>「可信」= `CompletionTimeCertain == true`（S-008）；`CertainQty` 为该需求本条事实的可信数量。
/// 只有可信条目才会进入本映射；未证条目**不入表**（父件按 `childUnavailable` fail-closed）。</para>
/// </summary>
internal sealed class LeadTimeOnlyAvailability
{
    internal required DateTime CompletionTime { get; init; }

    /// <summary>本条事实对应的可信数量（时间已证 ⇒ 需求数量；供数量闸比较逐边必要量）。</summary>
    internal required decimal CertainQty { get; init; }
}

/// <summary>
/// Phase 2: 初始有限产能排程
/// 文档：《APS_V1_1号位有限产能排程开发实施包_v1.2_20260906_PI_Position执行起点上下文冻结对齐版.md》§六 Phase 2
///
/// 职责：
/// - 按冻结策略执行初始排程（Forward/Backward/Mixed）
/// - 优先形成一版可行计划
/// - 为每个 LogicalProductionDemand 生成初步的 FinalTaskDraft
/// </summary>
internal class PhaseTwoInitialScheduler
{
    // ── 2026-11-09（0号位《同PI锚批优先排序与首个可行即停止 v1.0》）四模式进程级开关 ──
    //   LEGACY   = 原实现（**默认**，关闭时不改变任何业务结果）
    //   PI_ONLY  = 只做同 PI 过滤
    //   PI_SORT  = 同 PI 过滤 + 按交期/批量排序（仍全部试算）
    //   PI_FIRST = 同 PI + 排序 + 首个物理可行锚批评价完毕后停止
    //   启动时读取一次、进程内冻结；热路径不读环境变量。未知取值按 LEGACY 安全退回。
    private static readonly string P2AnchorModeFromEnv =
        Environment.GetEnvironmentVariable("APS_P2_ANCHOR_MODE") ?? "LEGACY";

    /// <summary>
    /// 测试专用覆盖。生产代码**从不调用**；未设置时行为与「只读环境变量」逐字相同。
    /// 存在理由：`P2AnchorModeFromEnv` 是进程级只读，单元测试无法在同一进程内切换四种模式，
    /// 而 §C 的反证矩阵需要逐模式验证。
    /// </summary>
    private static string? _p2AnchorModeOverride;

    internal static void OverrideAnchorModeForTest(string? mode) => _p2AnchorModeOverride = mode;

    /// <summary>
    /// 仅供 `LPS.APS.Tests`（`InternalsVisibleTo`）：暴露批形成结果，供 **P0-01** 直接反证
    /// 「整数拆批时投入侧不得均分」（需读到逐批 `PlannedProcessQty`，下游 Task 已被圆整/换算，读不出来）。
    /// 生产路径不变。
    /// </summary>
    internal static ExecutionBatchFormation BuildBatchFormationForTest(
        LogicalProductionDemand demand, BatchPolicyRuleSnapshot? policy, int count)
        => BuildBatchFormation(demand, policy, count);

    private static string P2AnchorMode => _p2AnchorModeOverride ?? P2AnchorModeFromEnv;
    private static bool P2FilterByPi => P2AnchorMode is "PI_ONLY" or "PI_SORT" or "PI_FIRST";
    private static bool P2SortAnchors => P2AnchorMode is "PI_SORT" or "PI_FIRST";
    private static bool P2StopAtFirstFeasible => P2AnchorMode == "PI_FIRST";

    // ── 2026-11-10 A6（0号位《Batch_Code_Review_and_Action_Plan v1.0》§4-A6 / §5.1 正交拆分）──
    //   问题：`LEGACY → PI_ONLY` 一次改了三件事（多 Op 候选 PI 过滤、单 Op 无 PI 快路、来源 PI 守卫），
    //     所以「2.19×」是**组合收益**，分不出单 Op 快路自己贡献多少。
    //   做法：把后两件拆成**独立的实验开关**，只在对照实验里覆盖，不改变四种模式的默认语义：
    //     · `APS_P2_SINGLEOP_FASTPATH=0|1` —— 单 Op「无 PI 直接跳过锚批扫描」快路
    //     · `APS_P2_SOURCE_PI_GUARD=0|1`  —— 单 Op「来源需求 PI 必须一致」守卫（含 P0-03 全份额核验）
    //   未设环境变量 ⇒ 回落到 `P2FilterByPi`（即四模式现有语义**逐字不变**）。
    //
    //   ⇒ 由此可构造 0号位 要求的正交对照：
    //     S0 = LEGACY
    //     S1 = PI_ONLY + FASTPATH=0 + GUARD=0    （只有旧的多 Op PI 过滤）
    //     S2 = PI_ONLY + FASTPATH=1 + GUARD=1    （本次报告的状态）
    //     S3 = S2 再多 Op 同 PI 索引（下一刀，未实施）
    //   **S1→S2 才是本轮新改动的增量**；S0→S2 是整组规则调整的总收益。
    private static readonly string? P2SingleOpFastPathFromEnv =
        Environment.GetEnvironmentVariable("APS_P2_SINGLEOP_FASTPATH");
    private static readonly string? P2SourcePiGuardFromEnv =
        Environment.GetEnvironmentVariable("APS_P2_SOURCE_PI_GUARD");
    private static string? _p2SingleOpFastPathOverride;
    private static string? _p2SourcePiGuardOverride;

    /// <summary>仅供 LPS.APS.Tests 做正交对照；生产路径不调用（默认仍由四种模式决定）。</summary>
    internal static void OverrideExperimentSwitchesForTest(string? singleOpFastPath, string? sourcePiGuard)
    {
        _p2SingleOpFastPathOverride = singleOpFastPath;
        _p2SourcePiGuardOverride = sourcePiGuard;
    }

    private static string? P2RawFastPath => _p2SingleOpFastPathOverride ?? P2SingleOpFastPathFromEnv;
    private static string? P2RawSourceGuard => _p2SourcePiGuardOverride ?? P2SourcePiGuardFromEnv;

    /// <summary>单 Op「无 PI 直接跳过锚批扫描」快路是否启用。缺省跟随 `P2FilterByPi`。</summary>
    private static bool P2SingleOpNoPiFastPath =>
        P2RawFastPath is null ? P2FilterByPi : P2RawFastPath != "0";

    /// <summary>单 Op「来源需求与全部份额成员 PI 必须一致」守卫是否启用。缺省跟随 `P2FilterByPi`。</summary>
    private static bool P2SourcePiGuard =>
        P2RawSourceGuard is null ? P2FilterByPi : P2RawSourceGuard != "0";
    /// <summary>
    /// 「按 Start 升序」的日历表缓存（2026-10-20 第五刀）。
    /// 键 = 资源 Id；值 = (源列表引用, 升序列表)。
    /// 生命周期 = 一次 <see cref="Schedule"/> 调用（方法入口清空），期间 <c>constraints</c> 的日历只读。
    /// </summary>
    /// <remarks>
    /// ── 为什么需要它 ──
    /// <c>FindForwardSlot</c> 原实现对**每次调用**都执行 <c>calendar.OrderBy(w =&gt; w.Start)</c>：
    /// 16k 档实测 <c>FindForwardSlot</c> 共 10,286 ms（13.9% ΣPhase）／700,222 次 × 14.69 µs，
    /// 而其中真正的找槽 <c>FindFirstAvailableSlot</c> 只占 2,284 ms ⇒ **约 8 s 是这次排序**（外加它每次都分配的迭代器/数组）。
    /// 但日历在 <c>PhaseOneConstraintBuilder.BuildResourceCalendars</c>（<c>:1231-1244</c>）里**建的时候就已经
    /// <c>OrderBy(slot =&gt; slot.Start)</c> 排好**、且全仓只有 <c>TryGetValue</c> 读、无任何就地写
    /// （已 grep 复核：<c>ResourceCalendars[</c> 的赋值只在 <c>SchedulingOrchestrator.cs:1173</c> 整体重建，不在求解内）。
    /// ⇒ 绝大多数调用时表已有序，此时 <c>OrderBy</c> 的结果与**原表逐元素相同**
    /// （<c>OrderBy</c> 是稳定排序，非递减序列排序后不变）⇒ 可直接用原表，零分配、零排序。
    /// **只有真的乱序时**才回落到原 <c>OrderBy(...).ToList()</c>（行为与改前逐字一致），且回落结果本身也进缓存。
    /// 不假设任何写入方维持有序 —— **首次见到某张日历表时自检一次**（O(C)），故对任意输入都保持原语义（零回归）。
    /// </remarks>
    /// <summary>
    /// 2026-10-27 四十三刀：原 `Dictionary` ⇒ `ConcurrentDictionary`。
    ///   **候选并行前置条件**：本缓存在 `FindFirstAvailableSlot` 热路径上被写（缓存未命中时），
    ///   候选并行后会有多线程同时写同一张 `Dictionary` ⇒ 轻则丢条目、重则内部结构撕裂抛异常。
    ///   换成并发字典后语义不变：值仍是 `(源列表引用, 升序列表)`，命中判据逐字相同；
    ///   同一资源被两线程同时未命中时各算一遍、后写覆盖，但两边算出的值**逐位相同**（纯函数）。
    /// </summary>
    private readonly ConcurrentDictionary<int, (List<TimeWindow> Source, List<TimeWindow> Ascending)> _calendarAscendingCache = new();

    /// <summary>
    /// 2026-10-20 十九刀：**超热路径的计数器缓存**（纯性能，口径逐字不变）。
    ///   `AsyncLocal&lt;T&gt;.Value` 每读一次几十纳秒；`FindFirstAvailableSlot` 在 16k 档被调 4,026 万次、
    ///   每次读 3 次 ⇒ 仅取值就吃掉秒级。本字段在 <see cref="Schedule"/> 入口取一次，
    ///   之后热路径走 <c>SolverDiagnostics</c> 的 <c>(Counters?)</c> 重载 —— 计数结果一个不差。
    ///   ⚠ 生命周期 = 一次 `Schedule()` 调用：作用域在 `FiniteCapacitySolver.SolveAsync:47` 建立并覆盖全程，
    ///   求解期间不会开/关作用域，故缓存一次与每次现读等价。
    /// </summary>
    private SolverDiagnostics.Counters? _diag;

    /// <summary>
    /// **K07 只读探针会话**（0号位 v2.7 §3.2 第一个生产接入点）。
    /// 生命周期 = 一次 <see cref="Schedule"/> 调用；<c>null</c> ⇒ 探针关闭（默认）。
    /// 只在<b>旧正排找槽返回 null 之后</b>复核统一原语，**不改任何判定**。
    /// </summary>
    private K07ProbeSession? _k07Probe;
    private K07ProbeMode _k07ProbeMode = K07ProbeMode.Off;

    /// <summary>
    /// 测试/开发注入：覆盖 K07 探针开关（布尔简写 → 开 = FailuresOnly）。
    /// <c>null</c> ⇒ 读 <see cref="K07ProbeModeOverride"/> 或环境变量 <c>APS_K07_PROBE</c>。
    /// **不是**生产参数、不落库、不进冻结 DDL。
    /// </summary>
    internal bool? K07ProbeOverride { get; set; }

    /// <summary>测试/开发注入：直接指定探针模式（含 CompareAll）；优先级高于 <see cref="K07ProbeOverride"/>。</summary>
    internal K07ProbeMode? K07ProbeModeOverride { get; set; }

    /// <summary>
    /// **K07 生产候选适配器会话**（0号位 v2.8 §2.2）。
    /// 生命周期 = 一次 <see cref="Schedule"/> 调用；<c>null</c> ⇒ 适配器关闭（默认，走旧路径）。
    /// </summary>
    private K07AdapterSession? _k07Adapter;
    private K07AdapterMode _k07AdapterMode = K07AdapterMode.Off;

    /// <summary>
    /// 测试/开发注入：把 P2 正排/倒排入口切到统一原语路径（v2.8 §2.2）。
    /// <c>null</c> / <see cref="K07AdapterMode.Off"/> ⇒ 旧路径逐字不变。
    /// **不是生产参数、无环境变量开关、不落库**；v2.8 明确「仍不授权正式启用」。
    /// </summary>
    internal K07AdapterMode? K07AdapterModeOverride { get; set; }

    /// <summary>
    /// 2026-10-25 性能（响应 2号位《真实域 Phase2 性能定位》请求 1）：占用表**键集基线**改为在 Phase2 入口拍**一次**。
    ///
    /// 【为什么只拍一次就够 —— 键集在整个 Phase2 恒定，三条独立码证】
    ///   ① <see cref="InitializeResourceOccupancy"/>（`:1196`）按 `request.Resources` **逐个预建**键；
    ///   ② <see cref="AddOccupancyWindow"/>（`:2563`）是 `occupancy[resourceId]` **直接索引**、**从不建键**
    ///      ⇒ 反过来，任何一次删键都会让后续同资源插入抛 `KeyNotFoundException`；
    ///   ③ 两个克隆点 `CloneOccupancy`（`:2484`）与两处整表采纳（`:1011-1016` / `:1893-1898`）都是**整表拷贝**，键集原样带过。
    ///
    /// 【旧写法的代价】每次合批试排都重算一遍全键 `HashSet`：实测 21,865 键、被调 **1,670,389** 次、
    ///   单次 607 微秒，累计 **1,014.3 秒 = Phase2 的 56.27%**（2号位 2026-10-23 读数，取自本文件埋点）。
    ///   拿到的却始终是同一个集合。
    ///
    /// ⚠ 为 null（未走 `Schedule` 入口，例如单测直调内部方法）⇒ 调用点回落到 `CaptureOccupancyResourceIds` 现算，
    ///   **语义与原实现逐位相同**，只是不再走热路径。
    /// </summary>
    private HashSet<int>? _occupancyBaselineResourceIds;

    /// <summary>
    /// 2026-10-27 四十三刀：**候选并行**开关。**默认关闭**；要试就显式设 `APS_P2_PARALLEL_CANDIDATES=1`。
    ///
    /// 【为什么可以并行 —— 隔离面已逐条核证】
    ///   · `FinalTaskDraft` 全部属性 `init-only`、`TimeWindow` 是 `readonly struct`
    ///     ⇒ 候选之间**只共享只读对象**（`TryMergeDemandIntoTask` 明写「因为 init-only 不能改已有对象」⇒ 新建 Task）。
    ///   · 占用表 / 份额表写入前一律 `EnsureOwned(...)` 深拷脱钩（`TryMergeDemandIntoTask:8133` 等），
    ///     且每个候选拿到的都是**自己那份**表 ⇒ 不会有两条线程写同一张 `List`。
    ///   · `constraints` 的候选内可写成员**只有两个**：`ProductTimeline`（逐候选 `realTimeline.Clone()`）
    ///     与 `TraceNotes`（追加）⇒ 由 `ShallowCloneForTrial()` 逐候选各给一份，父对象全程不被候选触碰。
    ///   · `batchGroupsIndex` 在候选循环**外**建好、循环内**只读**（`FindMergeableStageBatches` 对它无写入）。
    ///   · 两个热路径缓存（`_calendarAscendingCache` / `ConstraintContext.Phase2BlockedDetails`）已换 `ConcurrentDictionary`；
    ///     `SolverDiagnostics` 的 44 个计数器与 68 个热点槽已换 `Interlocked`。
    ///
    /// 【为什么必须关掉内层并行】`MergeFindTasks` 自带 16 路分段扫。若候选并行时仍 16 路，
    ///   6.8 候选 × 16 = 109 线程抢 20 个核 —— 四十刀（并行整表拷贝）就是这么翻车的（CPU 832→999 s、反而更慢）。
    ///   ⇒ 候选并行期间 `_candidateParallelActive = true`，内层退化为串行（见 `FindMergeableTasks`）。
    ///
    /// 【为什么默认关 —— PV190 run24/run25 实测反证（结果逐条列出，不留情面）】
    ///     · `[SHAPE] 候选并行: 并行批=0, 串行批=36,327, 平均候选数=1.00` ⇒ **并行分支一次都没进过**。
    ///       根因：`RunBatchPlan` 进来时 `plannedCandidates` 恒为 1 个 —— 真正的多候选循环在**上一层**
    ///       （`SelectBestBatchPlan` 转的是「批方案候选」，每批恰好 2 个）。
    ///       我当初拿「189,733 次候选试排 ÷ 28,970 次 `RunBatchPlan` = 6.55」推「一批 6.55 个候选」，
    ///       那个除法数的是**不同层**的两个量，结论是错的。
    ///     · 净用时（Phase2 开工 → 排到第 15,000 条）：run24（开）= **240.2 s**，run25（关）= **240.3 s**
    ///       —— 差 0.1 秒。**对速度的贡献为零**。
    ///   【四十四刀：已把并行挪到 `SelectBestBatchPlan` 那一层并**实测 —— 仍然不赚**】
    ///     隔离面全部做完了：12 个批分组可变成员打包成 `BatchGroupState`（`_bgTls` 线程本地）、
    ///     副状态跨批增量追赶主快照（不复制索引）、候选 1 用 `ShallowCloneForTrial()` 的私有上下文。
    ///     派发自证：`[SHAPE] 批方案候选并行（外层）: 并行派发=13,825, 串行派发=1` ⇒ **真跑起来了**，
    ///     不是四十三刀那种「开关开了但一次没进」。
    ///     同一份代码、同一台机器、背靠背 A/B（每轮 10 分钟档）：
    ///       · 并行关：`p2_done` @600s = **20,855**，到第 15,000 条净用时 = **240.3 s**，进程 CPU 844,781 ms
    ///       · 并行开：`p2_done` @600s =  19,652，到第 15,000 条净用时 =  260.3 s，进程 CPU 708,875 ms
    ///       ⇒ **慢 8.3%，而且 CPU 反而少用 16%** —— 不是没并上，是并上了更亏。
    ///     · 形状证据：`CloneTaskList` 单次 **211.7 → 360.0 µs（1.70×）**、
    ///       `CloneOccupancy` 单次 **284.2 → 453.5 µs（1.60×）**；候选耗时合计 242,273 → 482,770 ms（≈2×）。
    ///       两个线程同时做 O(N) 整表拷贝 ⇒ **内存带宽 + 工作站单线程 GC 撞墙**
    ///       （`IsServerGC=False`；全程分配 **404.5 GB**、GC 总停顿 **50 s**），
    ///       单次拷贝自己先慢 60~70%，省下的那一半时间还不够赔。
    ///   【由此得出的通则 —— 比这条优化本身值钱】**这台机器上瓶颈不是 CPU 闲着，是分配量太大。**
    ///     任何「多开线程」方案，只要每个线程都在搬 O(N) 大块内存，一律先亏后赚，别试。
    ///     要提速必须先削 `SelectBestBatchPlan` / `RunBatchPlan` 里那两个 O(N) 整表拷贝本身。
    ///   【留着不删的理由】隔离面、状态打包、副状态追赶、`ShallowCloneForTrial` 都已就绪且**实测零成本**
    ///     （并行关时净用时 240.3 s 与改前 run25 的 240.3 s 完全相同）。等 O(N) 拷贝削掉之后再开这个开关，
    ///     才是它该出场的时候。现在开 = 主动变慢。
    ///   【为什么默认关而不是删】关掉即零运行时成本；删了则下次还得从头核一遍隔离面。
    /// </summary>
    private static readonly bool CandidateParallelismEnabled =
        string.Equals(
            Environment.GetEnvironmentVariable("APS_P2_PARALLEL_CANDIDATES"),
            "1",
            StringComparison.Ordinal);

    /// <summary>
    /// 2026-10-27 四十三刀：候选并行**正在进行**。写入方 = `RunBatchPlan` 的 `Parallel.For` 前后各一次，
    /// 读取方 = `FindMergeableTasks`（决定内层分段扫要不要退回串行）。只在进入并行区前写一次 ⇒ 读侧无需同步。
    /// </summary>
    private bool _candidateParallelActive;

    /// <summary>
    /// 2026-11-03：`WORK_NO_CALENDAR` 追溯去重（`需求键|厂|From→To`）。同一规则对同一需求只写一条。
    /// </summary>
    private readonly HashSet<string> _handoffWorkNoCalendarKeys = new(StringComparer.Ordinal);

    /// <summary>
    /// 2026-11-25（0号位 v1.2 §3）：`STAGE_FACTORY_UNVERIFIED` 追溯去重（`需求键|ToStage`）。
    /// 同一需求同一 Stage 只写一条，避免规则表多条时刷屏。
    /// </summary>
    private readonly HashSet<string> _handoffFactoryUnverifiedKeys = new(StringComparer.Ordinal);

    /// <summary>
    /// **2026-10-25 未排原因自报**（响应 2号位《单域可复现样本》：1 条需求产出 0 Task 且槽位检索 **0 次**）。
    ///
    /// 【要解决的问题】Phase2 里能让一条需求「0 Task 且一次槽位检索都不做」的出口有**十几条**
    ///   （`continue` 型 Fail Closed 与 `return new List<FinalTaskDraft>()` 型早退），它们**全都不留任何字** ⇒
    ///   出口只能落到 Phase5 的泛化 `Phase 2 初始排程失败，Phase 4 修复未成功`，
    ///   「0 次」到底是「物料不足」「无合格资源」还是「压根没有工序」**分不出来**，而这三者指向完全相反的方向。
    ///
    /// 【本表的位置】2026-11-26 起**迁到 `ConstraintContext.Phase2BlockedDetails`**（候选试排各自一份）。
    ///   原先是本调度器的实例字段、只按需求键、**不分候选方案**；当时的注释以为
    ///   「同一需求各候选失败原因本就同源」——**实测证伪**：
    ///   `999634_191332` 的 2 批方案（批001 = 1400 件）与 3 批方案（批001 = 934 件）的 M102 工时
    ///   差 1.5 倍（5490.10 vs 3662.68 分钟），后写候选把内层明细覆盖成了**另一方案**的数，
    ///   最终报文出现「2 批的批数 + 3 批的工时」。0号位 据此要求核查「系数/投入/公式」，
    ///   查实结论是**诊断串方案**，不是排程算错。
    ///
    /// 【现在的语义】需求键 → **胜出候选**的自报出口正文；候选试排各写自己那份，只补回胜者。
    ///   · **纯诊断**：只用于 Phase5 出口的 `SolveTraceNote.Message`（人可读正文），
    ///     **不改任何 `Reason`、不改任何归属、不改 Success、不改任务集合**。
    /// </summary>

    /// <summary>
    /// **候选 Path 因 Routing 环被剔除时的去重键**（2026-11-02）。
    ///   键 = `需求键|RouteCode|PathId`；同一 (需求, 路径) 只写一条 `SolveTraceNote`，避免多轮尝试重复堆行。
    ///   并发安全口径与 <see cref="ConstraintContext.Phase2BlockedDetails"/> 一致（候选并行下写入方可能在不同线程）。
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _routingCycleTraceKeys = new(StringComparer.Ordinal);

    /// <summary>
    /// 登记一条需求在 Phase2 的自报出口正文（**纯诊断**，见 <see cref="ConstraintContext.Phase2BlockedDetails"/>）。
    ///   后写覆盖 —— 同一需求多次尝试只保留最后一次。
    /// </summary>
    /// <summary>
    /// **2026-11-21**：`P2_NO_ROUTING` 的**冻结分因**（只产诊断正文，不改官方 Reason 码）。
    /// <para>依据：09 验收包 v2.3 G0-C-02「无Routing Stage 缺合法小时 LT ⇒ `STAGE_LEADTIME_MISSING`，
    /// 受影响需求局部未排、其他需求继续」；废止覆盖清单 v1.11 O-009「只形成 StageTimingNode，不生成 Task」。</para>
    /// <para>三档：①有 routeless 提前期片且**全部命中 LT** ⇒ 只做 StageTiming；②有片但**缺 LT** ⇒ `STAGE_LEADTIME_MISSING`；
    /// ③连 Stage 链都没有 ⇒ StageTimingNode 也无从形成（缺 `StageSequenceChains`/StagePath）。</para>
    /// </summary>
    private static string ClassifyNoRouting(
        LogicalProductionDemand demand,
        DomainSolveRequest request,
        ConstraintContext constraints,
        DemandChainResolver.Index chainIndex)
    {
        // ⚠ 不能用 `RoutelessLeadStepsByDemand`：它只登记「**有 Routing 的物料**中间的无 Routing Stage」，
        //   对「整个物料一条 Routing 都没有」**不生成条目**（实测 134/134 全落空 ⇒ 误判成"无 Stage 链"）。
        //   ⇒ 直接读本次入参的两个原始载体：`StageSequenceChains`（链）与 `StageLeadTimes`（LT）。
        // 2026-11-25（A31③）：逐需求取链（绑定优先、无绑定行才回落物料级兼容载体）。
        //   同时把「载体未投影」与「2号位 判定本需求无链」分开报——两者未排成因不同（0号位 §3 S3）。
        if (!DemandChainResolver.TryResolve(chainIndex, demand, out var chainStages, out var chainSource)
            || chainStages.Count == 0)
        {
            return chainSource == DemandChainResolver.ChainSource.BindingNoChain
                ? "［分因：**本需求本次无可用链**（绑定 `Status` 为 `NO_CHAIN`/`NO_ANCHOR`/`CONFLICT`）⇒ StageTimingNode 也无从形成］"
                : "［分因：**无 Stage 链**（既无逐需求绑定，物料级 `StageSequenceChains` 也无此物料）⇒ StageTimingNode 也无从形成］";
        }

        // ── 2026-11-25 修正（0号位 §3 T4「根因须指向最早真实阻断」）──
        //   原实现只要「链上都有 LT」就报「有合法 LT ⇒ 只形成 StageTimingNode」，
        //   但本方法**只在未排分支被调用** ⇒ 文案读起来像"已放行"，与"未排"结果自相矛盾。
        //   实测样本 `999634_72`（链 BJ_ASSY>BJ_FINAL，`BJ_FINAL` 有 LT 但无部门）即此形态：
        //   文案写"有合法 LT"，真实阻断是**缺部门⇒无合法 WORK 窗**。
        //   ⇒ 改为**与 `IsRoutelessTimingOnly` 完全同源**地逐门禁复核：
        //     它为什么返回 false，这里就报哪一道，文案与结果不可能再打架。

        // ③ 输入含工序行（真·非无 Routing）
        if (constraints.MaterialsWithRoutingInput.Contains(demand.MaterialId))
        {
            return "［分因：输入**含**本物料的工序行但未建出 Routing 图（我方 `BuildRoutingGraphs`）"
                 + "⇒ 按未排，不以「无 Routing」放行］";
        }

        // ④ 起点必须在链内
        if (!string.IsNullOrWhiteSpace(demand.StartStageCode)
            && !chainStages.Any(s => string.Equals(s.StageCode, demand.StartStageCode, StringComparison.Ordinal)))
        {
            return $"［分因：`StartStageCode='{demand.StartStageCode}'` **不在本需求的 Stage 链内**"
                 + $"（链={string.Join(">", chainStages.Select(s => s.StageCode))}）⇒ 起点非法，按未排］";
        }

        // 无工序行时无法把 StartOperationCode 映射到 Stage
        if (!string.IsNullOrWhiteSpace(demand.StartOperationCode))
        {
            return $"［分因：`StartOperationCode='{demand.StartOperationCode}'` 无工序行可映射到 Stage"
                 + "⇒ 无法确定起点，按未排（与 Phase1 BFS 起点同口径）］";
        }

        // ② 链上（在范围内的）每段：LT + 合法 WORK 窗口 —— 用与 `IsRoutelessTimingOnly` **同一函数**预演
        var startSeq = 0;
        if (!string.IsNullOrWhiteSpace(demand.StartStageCode))
        {
            startSeq = chainStages
                .Where(s => string.Equals(s.StageCode, demand.StartStageCode, StringComparison.Ordinal))
                .Select(s => s.StageSeq)
                .DefaultIfEmpty(0)
                .Min();
        }
        var inScope = chainStages.Where(s => s.StageSeq >= startSeq).ToList();
        if (inScope.Count == 0)
        {
            return "［分因：按起点裁剪后**在范围内的 Stage 为空** ⇒ StageTimingNode 无从形成，按未排］";
        }

        var cu = request.PlanningStart;
        var ltFacts = request.StageLeadTimes
            .Where(f => f.MaterialId == demand.MaterialId)
            .ToDictionary(f => f.StageCode, f => f, StringComparer.Ordinal);
        foreach (var step in inScope)
        {
            if (!ltFacts.TryGetValue(step.StageCode, out var lt))
            {
                return $"［分因：无Routing Stage `{step.StageCode}` **缺合法小时 LT**"
                     + "⇒ 按冻结记 `STAGE_LEADTIME_MISSING`，本需求局部未排］";
            }

            if (!StageTimingNodeBuilder.TryAdvanceByWorkHoursWithFactory(
                    request, demand, step.StageCode, cu, lt.LeadTimeHours, out var cuEnd, out var workReason,
                    out var usedFactory, lt.IsLeadTimeOnly,
                    stageFactoryIdByDemandStage: constraints.StageFactoryIdByDemandStage))
            {
                return $"［分因：无Routing Stage `{step.StageCode}` **无合法 WORK 窗口**"
                     + (string.IsNullOrWhiteSpace(workReason) ? string.Empty : $"（{workReason}）")
                     + "⇒ 缺口日历/部门事实，本需求局部未排；不假造时间］";
            }

            cu = cuEnd;
        }

        // 走到这里说明各门禁都过 —— 理论不可达（调用点只在 `IsRoutelessTimingOnly` 返回 false 时进入）。
        return "［分因：各门禁复核均通过但未被放行 ⇒ **判据不同源，需排查**（不应出现）］";
    }

    /// <summary>
    /// **O-009 判定**（0号位 2026-11-23 §二A）：该需求是否属于「**合法无 Routing、只形成 StageTimingNode**」。
    ///
    /// <para>三条**同时**成立才返回 true：
    /// ① 本次输入含该物料的 `StageSequenceChains` 且链非空；
    /// ② 链上**每个** Stage 都有合法小时 LT（`StageLeadTimes` 命中 MaterialId+StageCode）；
    /// ③ 输入**不含**该物料的任何工序行（`MaterialsWithRoutingInput` 未命中）——真·无 Routing。</para>
    ///
    /// <para><b>为什么 ③ 必须是硬条件</b>：若输入含工序行却未建出图，那是**我方 `BuildRoutingGraphs`** 的问题，
    /// 借"无 Routing"放行会把它掩盖成合法计时；这类仍按未排，留待单独整改。</para>
    ///
    /// <para><b>为什么不能只按链放行</b>：缺 LT 时按冻结是 `STAGE_LEADTIME_MISSING`、本需求局部未排；
    /// 没有链时 StageTimingNode 也无从形成（`StageTimingNodeBuilder.Build` 需要链与 LT 才能产段）。</para>
    /// </summary>
    private static bool IsRoutelessTimingOnly(
        LogicalProductionDemand demand,
        DomainSolveRequest request,
        ConstraintContext constraints,
        DemandChainResolver.Index chainIndex)
    {
        // ③ 输入含工序行 ⇒ 不是"合法无 Routing"，维持未排（可能是 BuildRoutingGraphs 缺陷）
        if (constraints.MaterialsWithRoutingInput.Contains(demand.MaterialId))
        {
            return false;
        }

        // ① 必须有权威 Stage 链（2026-11-25 A31③：逐需求取链，绑定优先）
        if (!DemandChainResolver.TryResolve(chainIndex, demand, out var chainStages, out _)
            || chainStages.Count == 0)
        {
            return false;
        }

        // ④ 起点必须在链内（2026-11-24 实测修复）：
        //   Phase1 `ResolveChainStagesInScope` 会按 `StartStageCode` 裁剪可达 Stage；若起点在链内**定位不到**，
        //   可达集为空 ⇒ Phase5 一段也产不出 ⇒ 会变成"既不进未排、也没有 StageTimings"的**静默丢失**
        //   （实测 FRL 8,218 条放行里有 280 条正是此形态：`StartStageCode='TJ_MACH'`，链只有 `TJ_OUTS`）。
        if (!string.IsNullOrWhiteSpace(demand.StartStageCode)
            && !chainStages.Any(s => string.Equals(s.StageCode, demand.StartStageCode, StringComparison.Ordinal)))
        {
            return false;
        }

        // 无工序行时无法把 `StartOperationCode` 映射到 Stage ⇒ 保守按未排（与 Phase1 BFS 起点同口径）
        if (!string.IsNullOrWhiteSpace(demand.StartOperationCode))
        {
            return false;
        }

        // 按起点裁剪后的**在范围 Stage**（与 Phase1 同口径：`StageSeq >= 起点 Seq`）
        var startSeq = 0;
        if (!string.IsNullOrWhiteSpace(demand.StartStageCode))
        {
            startSeq = chainStages
                .Where(s => string.Equals(s.StageCode, demand.StartStageCode, StringComparison.Ordinal))
                .Select(s => s.StageSeq)
                .DefaultIfEmpty(0)
                .Min();
        }

        var inScope = chainStages.Where(s => s.StageSeq >= startSeq).ToList();
        if (inScope.Count == 0)
        {
            return false;
        }

        // ② 链上每个（在范围内的）Stage 都要有合法小时 LT（缺一段即 STAGE_LEADTIME_MISSING，不得局部编时间），
        //    并且**必须在合法 WORK 窗口内推得动**（0号位 §二 表：「缺 LT/Calendar 只让受影响 Demand 正常未排，
        //    禁止假 Task/假时间」）。此处用与 Phase5 **同一函数** `TryAdvanceByWorkHours` 预演，
        //    保证"放行"与"真的能产出 StageTiming 段"是同一条判据 —— 否则会出现"既未排、也无时间"的静默丢失。
        var cu = request.PlanningStart;
        var ltFacts = request.StageLeadTimes
            .Where(f => f.MaterialId == demand.MaterialId)
            .ToDictionary(f => f.StageCode, f => f, StringComparer.Ordinal);

        foreach (var step in inScope)
        {
            if (!ltFacts.TryGetValue(step.StageCode, out var lt))
            {
                return false;
            }

            if (!StageTimingNodeBuilder.TryAdvanceByWorkHoursWithFactory(
                    request, demand, step.StageCode, cu, lt.LeadTimeHours, out var cuEnd, out _,
                    out var usedFactory, lt.IsLeadTimeOnly,
                    stageFactoryIdByDemandStage: constraints.StageFactoryIdByDemandStage))
            {
                // WORK 窗口不足 / 无部门上下文 / 无日历 ⇒ 本需求仍按未排（不假设 7×24、不假造时间）
                return false;
            }

            cu = cuEnd;
        }

        return true;
    }

    /// <summary>
    /// **2026-12-16 D1（v1.9 §1「合法无 OP 按 Stage WORK LT」）：在范围链内「纯 LT 尾段」判定。**
    ///
    /// <para><b>它补的是哪个缺口</b>：`BuildRoutingGraphs` 是**物料级**的
    /// （`PhaseOneConstraintBuilder.cs:1304`）。同一物料只要**另有需求**从工序所在 Stage 起排，
    /// 图就被建出来并共享 ⇒ 本需求 `TryGetRoutingGraphs` **命中** ⇒ 不走 `:1427` 的无图分支
    /// ⇒ 起点段在图里无工序 ⇒ `GetOperationsFromStage` 空 ⇒ 全候选空 ⇒ `P2_NO_OPERATIONS` 整条未排。
    /// 而本需求自己的**权威链**里，起点及其之后**一段工序都没有**，按冻结本应只形成 StageTimingNode。</para>
    ///
    /// <para><b>实测</b>：CYL/PV999745 的 251 裁空里 B 类 116 条即此形状
    /// （单段链＝起点：CN6_MACH 90 / TJ_OUTS 18 / SH_MACH 8；工序行全在别厂 Stage：TJ_MACH 111 等；
    /// 逐条载体核证 LT/MSDC/厂级 WORK 窗**全齐**）。反例
    /// `K06D1OutOfChainRoutingTests.B跨需求污染_邻需求从工序段起排_本需求仍应只计时` 已复现。</para>
    ///
    /// <para><b>与 `IsRoutelessTimingOnly` 的唯一差别 = 条件③的口径</b>：
    /// 那里用 `MaterialsWithRoutingInput`（**整个输入**含该物料工序行，物料级、未按链裁剪），
    /// 本处改用**在范围链内**是否真有工序。条件③的原始用途（「有行却未建图 ⇒ 我方
    /// `BuildRoutingGraphs` 缺陷，不得借无 Routing 掩盖」）**完整保留**：
    /// 只要在范围链内**任何**一段带工序，本函数立刻返回 false。</para>
    ///
    /// <para><b>为什么不含混合链（A1 那 21 条）</b>：若起点无 OP 但**链序在后**有 OP，
    /// 在范围链内就仍有工序 ⇒ 本函数返回 false，行为逐字不变。
    /// 那类要「推进到首个有 OP 阶段起排」，而链首无 OP 段的 LT 目前**不登记为硬下界**
    /// （`PhaseOneConstraintBuilder.cs:1010` / `:1013-1015`「链首不在 R09-③『中间』范围内，本次不扩」）
    /// ⇒ 只推进起点会让 Task 在 `PlanningStart` 即开工＝**凭空起排**，比未排更坏。
    /// 故 A1 须先经 0号位 批准扩 R09-③ 范围，本轮**不落半修**。</para>
    ///
    /// <para><b>不放宽任何真实缺配</b>：LT 缺一段、WORK 推不动、缺部门身份 ⇒ 一律 false（仍局部未排），
    /// 与 `IsRoutelessTimingOnly` 用**同一个** `TryAdvanceByWorkHoursWithFactory`，
    /// 保证「放行」与「Phase5 真能产出 StageTiming 段」同源，不产生「既未排也无时间」的静默丢失。</para>
    /// </summary>
    /// <param name="materialOpStagesInGraphs">
    /// 本物料**已建出的图**里出现过的 StageCode 集合（部门锁定后、未按起点裁剪）。
    /// 由调用点从 `plannedCandidates[].Graph.Operations` 现成取，不额外扫全表。
    /// </param>
    private static bool IsInScopePureLeadTimeTail(
        LogicalProductionDemand demand,
        DomainSolveRequest request,
        ConstraintContext constraints,
        DemandChainResolver.Index chainIndex,
        HashSet<string> materialOpStagesInGraphs)
    {
        // 无起点身份 ⇒ 不判（与既有同口径，不猜链首）
        if (string.IsNullOrWhiteSpace(demand.StartStageCode))
        {
            return false;
        }

        // 无工序行时无法把 StartOperationCode 映射到 Stage ⇒ 保守未排（与既有同口径）
        if (!string.IsNullOrWhiteSpace(demand.StartOperationCode))
        {
            return false;
        }

        if (!DemandChainResolver.TryResolve(chainIndex, demand, out var chainStages, out _)
            || chainStages.Count == 0)
        {
            return false;
        }

        if (!chainStages.Any(s => string.Equals(s.StageCode, demand.StartStageCode, StringComparison.Ordinal)))
        {
            return false;
        }

        var startSeq = chainStages
            .Where(s => string.Equals(s.StageCode, demand.StartStageCode, StringComparison.Ordinal))
            .Select(s => s.StageSeq)
            .DefaultIfEmpty(0)
            .Min();

        var inScope = chainStages.Where(s => s.StageSeq >= startSeq).ToList();
        if (inScope.Count == 0)
        {
            return false;
        }

        // ★ 在范围链内**任何**一段带工序 ⇒ 不是纯 LT 尾段（含 A1 混合链）⇒ 立即 false，行为不变。
        //   这一步同时保住了条件③的原始用途：在范围内有行却没排上，仍按未排留待单独整改。
        foreach (var step in inScope)
        {
            if (materialOpStagesInGraphs.Contains(step.StageCode))
            {
                return false;
            }
        }

        // 逐段 LT + WORK 推进：与 IsRoutelessTimingOnly ② 逐字同源
        var cu = request.PlanningStart;
        var ltFacts = request.StageLeadTimes
            .Where(f => f.MaterialId == demand.MaterialId)
            .ToDictionary(f => f.StageCode, f => f, StringComparer.Ordinal);

        foreach (var step in inScope)
        {
            if (!ltFacts.TryGetValue(step.StageCode, out var lt))
            {
                return false;
            }

            if (!StageTimingNodeBuilder.TryAdvanceByWorkHoursWithFactory(
                    request, demand, step.StageCode, cu, lt.LeadTimeHours, out var cuEnd, out _,
                    out var usedFactory, lt.IsLeadTimeOnly,
                    stageFactoryIdByDemandStage: constraints.StageFactoryIdByDemandStage))
            {
                return false;
            }

            cu = cuEnd;
        }

        return true;
    }

    /// <summary>
    /// **2026-12-16 D1-a 第二步（v1.9 执行函 §6 第 84 行「支持 LT→OP」）：链首无 OP 段 ⇒ 推进起点。**
    ///
    /// <para><b>补的缺口</b>：起点 Stage 在权威链内、本身**合法无工序**，而**链序在后**的 Stage 有工序
    /// ⇒ `GetOperationsFromStage` 按起点裁出空列表 ⇒ 全候选空 ⇒ `P2_NO_OPERATIONS` **整条误判未排**。
    /// 实测 CYL/PV999745 的 251 裁空里 A1 **21 条**（BJ_MACH 13 / BJ_EXTRU 8）即此形状。</para>
    ///
    /// <para><b>与第一步的分工</b>：第一步（r15096）在 Phase1 把链首段以 `FromStageCode = 空` **登记**；
    /// 本步消费它 —— ①把起点推进到该段的 `ToStageCode`（首个有 Routing 的 Stage）；
    /// ②把链首各 leg 的 LT 按 Stage 真实厂/Dept/WORK 小时**逐段推**成硬下界
    /// （见 <see cref="TryResolveRoutelessHeadFloor"/>，施加在 `ScheduleDemandOperationsCore`）。
    /// **两件必须同时做**：只推进起点会让 Task 在 `PlanningStart` 即开工＝**跳过前置工艺时间**，比未排更坏。</para>
    ///
    /// <para><b>为什么不走 `RoutelessLeadTimePolicy`</b>：`FindLegs:184` 要求 from/to **均非空**
    /// ⇒ 链首段（From 空）与链尾段（To 空）它一律取不到。本处**直接读登记表**，
    /// 推时仍用与 `IsRoutelessTimingOnly` / Phase5 **同一个** `TryAdvanceByWorkHoursWithFactory`。</para>
    ///
    /// <para><b>不放宽任何真实缺配</b>：缺链 / 起点不在链内 / 有工序级起点 / 链首段未登记 /
    /// 任一 leg 缺 LT 或 WORK 推不动 / 目标 Stage 不在本候选图内 ⇒ 一律 false（**保持原未排**）。
    /// **A/B 续排**（`IsContinuation`）与**带 PI 身份**的需求一律不推进：前者起点是执行进度事实、
    /// 后者 PI 数量闸按 `(PI, 物料, StartStageCode)` 记账，改起点会把量记到别的 Stage 账上。</para>
    /// </summary>
    /// <param name="headToStageCode">推进后的起点 Stage（= 链首段的 `ToStageCode`）。</param>
    private static bool TryResolveRoutelessHeadAdvance(
        LogicalProductionDemand demand,
        DomainSolveRequest request,
        ConstraintContext constraints,
        DemandChainResolver.Index chainIndex,
        RoutingGraph graph,
        out string headToStageCode)
    {
        headToStageCode = string.Empty;

        // 续排起点 = 执行进度事实（5号位 交付），不是可推导的工艺位置 ⇒ 不猜、不改身份。
        if (demand.IsContinuation)
        {
            return false;
        }

        // PI 法定数量闸的目标 Stage 就是 StartStageCode（`FormExecutionBatches`）⇒ 本轮不动带 PI 的需求。
        if (!string.IsNullOrWhiteSpace(demand.ProductionInstructionNo))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(demand.StartStageCode))
        {
            return false;
        }

        // 有工序级起点 ⇒ 无法把它映射到推进后的 Stage（与既有 routeless 判定同口径，保守未排）。
        if (!string.IsNullOrWhiteSpace(demand.StartOperationCode))
        {
            return false;
        }

        if (!constraints.RoutelessLeadStepsByDemand.TryGetValue(demand.LogicalDemandKey, out var steps)
            || steps is null)
        {
            return false;
        }

        // 链首段：`FromStageCode` 为空（Phase1 `BuildRoutelessLeadSteps` 的对称分支登记）。
        ConstraintContext.RoutelessLeadStep? head = null;
        foreach (var step in steps)
        {
            if (step.FromStageCode.Length == 0 && step.ToStageCode.Length > 0)
            {
                head = step;
                break;
            }
        }

        if (head is null || head.Value.Legs is not { Count: > 0 })
        {
            return false;
        }

        var toStage = head.Value.ToStageCode;

        // 目标 Stage 必须**真有工序**，否则推进后仍裁空（不做无意义的改道）。
        var hasOpsAtTarget = false;
        foreach (var key in graph.Operations.Keys)
        {
            if (string.Equals(key.StageCode, toStage, StringComparison.Ordinal))
            {
                hasOpsAtTarget = true;
                break;
            }
        }

        if (!hasOpsAtTarget)
        {
            return false;
        }

        // 权威链：目标必须**严格在起点之后**（链序），且起点自身在链内。
        if (!DemandChainResolver.TryResolve(chainIndex, demand, out var chainStages, out _)
            || chainStages.Count == 0)
        {
            return false;
        }

        var startSeq = int.MaxValue;
        var toSeq = int.MaxValue;
        foreach (var s in chainStages)
        {
            if (string.Equals(s.StageCode, demand.StartStageCode, StringComparison.Ordinal) && s.StageSeq < startSeq)
            {
                startSeq = s.StageSeq;
            }

            if (string.Equals(s.StageCode, toStage, StringComparison.Ordinal) && s.StageSeq < toSeq)
            {
                toSeq = s.StageSeq;
            }
        }

        if (startSeq == int.MaxValue || toSeq == int.MaxValue || toSeq <= startSeq)
        {
            return false;
        }

        // 链首各 leg 必须逐段可证（缺 LT / WORK 推不动 ⇒ 不推进，保持原未排，**不臆造 0 或 72h**）。
        if (!TryResolveRoutelessHeadFloor(demand, request, constraints, head.Value.Legs, out _))
        {
            return false;
        }

        headToStageCode = toStage;
        return true;
    }

    /// <summary>
    /// 把**链首无 OP 段**的提前期按 Stage 真实厂/Dept/WORK 小时逐段推成**硬下界**。
    ///
    /// <para>从 `request.PlanningStart` 起算 —— 链首段之前没有任何真实 Task，它就是本需求的时间原点。
    /// 与 `IsRoutelessTimingOnly:466` / `IsInScopePureLeadTimeTail:581` **同源同函数**，
    /// 保证「放行的下界」与「Phase5 真能产出的 StageTiming 段」不是两套算法。</para>
    ///
    /// <para><b>LT = 0 是合法命中值</b>（时间确定、不需要 WORK 窗），由
    /// `TryAdvanceByWorkHoursWithFactory:939` 原样处理；**缺 LT**（`LeadTimeResolved=false`）
    /// 或 WORK 推不动 ⇒ 返回 false，调用方**不得**据此排程。</para>
    /// </summary>
    private static bool TryResolveRoutelessHeadFloor(
        LogicalProductionDemand demand,
        DomainSolveRequest request,
        ConstraintContext constraints,
        IReadOnlyList<ConstraintContext.RoutelessLeadLeg> legs,
        out DateTime floor)
        // 2026-12-16：链首段推时收进 `RoutelessLeadTimePolicy.TryAdvanceLegs` 唯一实现 ——
        //   Phase5 压实/段优化要读同一条下界（见 `AdvanceHead`），各写一份迟早分叉（本类立类原则）。
        //   语义逐字不变：从 PlanningStart 起逐 leg 推，任一未解析/推不动 ⇒ false、floor 原值。
        => RoutelessLeadTimePolicy.TryAdvanceLegs(
            request, constraints, demand, legs, request.PlanningStart, out floor);

    private static void RecordPhase2Block(ConstraintContext constraints, string? demandKey, string text)
    {
        if (string.IsNullOrEmpty(demandKey)) return;
        // 2026-11-26：改写到**上下文里**的那一份（候选试排各一份）。
        //   原实现写「调度器实例字段」、只按 demandKey 键、**不分候选方案** ⇒ 后写候选覆盖先写候选，
        //   最终报文会把「选中方案的批数」和「另一候选方案的工时」拼一起
        //   （999634_191332 实测：2 批的批数 + 3 批候选的 3662.68 分钟，与 2 批的 5490.10 差 1.5 倍）。
        constraints.Phase2BlockedDetails[demandKey!] = text;
    }

    /// <summary>
    /// **结构化出口登记**（2026-12-02，0号位 v2.6 §2 I-07「A-2 失败原因下沉」）。
    ///
    /// <para>与只写文本的重载并存：文本仍写（人读/既有消费点零变化），
    /// 同时把**产生出口当下就已知的**第一拒绝条件、根因、级联来源、证据等级写进
    /// <see cref="ConstraintContext.Phase2BlockDiagnostics"/>，供 Phase5 直接读字段。</para>
    ///
    /// <para>⚠ <b>不是按码名事后推断</b>：这里的 code 是**该出口自己传入**的，
    /// 各调用点按自己的真实判据选择；Phase5 不做文本解析、不做关键词匹配。</para>
    /// </summary>
    private static void RecordPhase2Block(
        ConstraintContext constraints,
        string? demandKey,
        string firstRejectionCode,
        string rootCauseCode,
        string evidenceLevel,
        string text,
        string? cascadeSourceDemandKey = null,
        IReadOnlyList<string>? candidateRejectionCodes = null,
        bool budgetExhausted = false)
    {
        if (string.IsNullOrEmpty(demandKey)) return;

        constraints.Phase2BlockedDetails[demandKey!] = text;
        constraints.Phase2BlockDiagnostics[demandKey!] = new Phase2BlockDiagnostic
        {
            FirstRejectionCode = firstRejectionCode,
            RootCauseCode = string.IsNullOrEmpty(rootCauseCode) ? firstRejectionCode : rootCauseCode,
            CascadeSourceDemandKey = cascadeSourceDemandKey,
            CandidateRejectionCodes = candidateRejectionCodes ?? Array.Empty<string>(),
            BudgetExhausted = budgetExhausted,
            EvidenceLevel = string.IsNullOrEmpty(evidenceLevel) ? Phase2BlockEvidence.Unknown : evidenceLevel,
            Detail = text
        };
    }

    /// <summary>
    /// 2026-10-27 四十四刀：批分组增量缓存的**全部可变状态**打包成一个对象。
    ///
    /// 【为什么要打包】原先这 12 个成员直接挂在调度器实例上 ⇒ `SelectBestBatchPlan` 的两个批方案候选
    ///   只能**串行**跑（共用同一份索引，并行必然互相踩）。打包后每个候选槽位各持一份，就能并行。
    ///
    /// 【为什么用「同名转发属性」而不是全仓改名】这 12 个成员在 7 个方法里有 167 处引用，
    ///   逐个改名等于把一份已被实测验证过等价性的代码整体重写一遍，风险远大于收益。
    ///   改成同名转发属性 ⇒ **零改动引用点**；编译器内联后与直接访问字段同速。
    ///
    /// 【隔离机制】`_bgTls` 是 `[ThreadStatic]`：并行算候选时每个线程各自指向自己的那份状态；
    ///   串行路径（落地路径 / 非并行候选）下恒为 `null` ⇒ 一律落到 `_bgReal`，**行为与改前逐字相同**。
    ///   线程入口必须在 `try/finally` 里设/清，否则线程池线程复用时会把状态串到别的任务上。
    /// </summary>
    private sealed class BatchGroupState
    {
        public readonly Dictionary<string, List<FinalTaskDraft>> Reuse = new(StringComparer.Ordinal);
        public readonly List<List<FinalTaskDraft>> BucketPool = new();
        public int BucketPoolUsed;
        public readonly Dictionary<(int MaterialId, int FactoryId), List<List<FinalTaskDraft>>> MfIndex = new();

        /// <summary>
        /// ⚠ 副状态的这一项**故意与主状态共用同一个 `List` 实例**（见 `AttachBatchGroupState` 注释）：
        ///   试排路径（`rebindOwner:false`）只读快照、从不追加；真正会改快照的只有权威真表那条分支。
        /// </summary>
        public List<FinalTaskDraft> Snapshot = new();

        public bool SnapshotValid;
        public List<FinalTaskDraft>? SnapshotOwner;
        public bool OverlayActive;
        public Dictionary<string, int>? OverlayCounts;
        public List<(string Key, (int MaterialId, int FactoryId) MfKey)>? OverlayCreated;
        public int OverlayAppendedTo = -1;
        public List<FinalTaskDraft>? OverlayTailRefs;

        /// <summary>
        /// 2026-10-27 四十四刀：本状态的桶**基线**已经追赶到主快照的哪个下标（**只有副状态用**）。
        ///   副状态跨批复用 ⇒ 每批开头只需补 `[SyncedTo, 快照长)` 这一段，O(增量)。
        ///   `-1` = 尚未打底，必须整份重建。
        /// </summary>
        public int SyncedTo = -1;
    }

    /// <summary>主状态（权威真表 + 落地路径 + 串行候选）。</summary>
    private readonly BatchGroupState _bgReal = new();

    /// <summary>并行候选线程各自的状态；串行路径下恒为 `null`。</summary>
    [ThreadStatic]
    private static BatchGroupState? _bgTls;

    private BatchGroupState _bg => _bgTls ?? _bgReal;

    /// <summary>
    /// 2026-10-27 四十四刀：**副状态**（候选 1 专用），跨批复用、增量追赶主快照。
    ///   ⚠ 绝不能每批 `new` 一个：首次打底要整表重建 5,252 µs × 15,092 批 = 79 s，收益全被吃掉。
    /// </summary>
    private BatchGroupState? _bgTrial;

    /// <summary>（原 `_batchGroupsReuse`）2026-10-20 十四刀：`BuildBatchGroupsIndex` 的**容器复用**（语义逐字等价，只省分配）。
    ///   每次重建 = `Clear()` 后按原次序重新填充 ⇒ 枚举序仍等于「首次出现次序」，桶内仍按任务表次序。
    ///   ⚠ 调用方只读且不逃逸（见该方法注释里的消费点清单）。</summary>
    private Dictionary<string, List<FinalTaskDraft>> _batchGroupsReuse => _bg.Reuse;

    /// <summary>（原 `_bucketPool`）2026-10-20 十四刀：`_batchGroupsReuse` 的桶 `List` 池，按序取用，池不够才新建。</summary>
    private List<List<FinalTaskDraft>> _bucketPool => _bg.BucketPool;

    /// <summary>（原 `_bucketPoolUsed`）2026-10-20 十四刀：本轮重建已从 `_bucketPool` 取用到的位置（每次重建归零）。</summary>
    private int _bucketPoolUsed
    {
        get => _bg.BucketPoolUsed;
        set => _bg.BucketPoolUsed = value;
    }

    /// <summary>
    /// 2026-10-20 十八刀：`_batchGroupsReuse` 的 **(物料, 工厂) 分桶**，供 `FindMergeableStageBatches`
    /// 只扫「同物料同工厂」的分组，而不是每需求把全部批分组扫一遍。
    ///
    /// 【为什么】`FindMergeableStageBatches` 主循环的第一条**有效**过滤就是
    ///   `anchorTask.MaterialId != demand.MaterialId` / `FactoryId` 两个 `int` 比较，
    ///   而它前面已按 `group.Count` 挡掉了大部分。实测（`★候选扫描`）：
    ///     16k 档 35,548 次扫描 × 平均 4,226 组 = **1.50 亿次**分组迭代（`MergeAnchorScan` 2,153 ms）；
    ///     40k 档 88,926 次 × 平均 10,400 组 = **9.25 亿次**（19,586 ms = ΣPhaze 的 4.8%）。
    ///   ⇒ 这是一条 **O(分组数) × O(需求数)** 的项，随规模**平方级**增长。
    ///
    /// 【等价性】桶的**插入次序 = 分组首次创建的次序 = `groups.Values` 的枚举次序**
    ///   （`Dictionary` 无删除 ⇒ 枚举序 = 插入序；本索引在 `AddToGroup` 建组时同步登记）
    ///   ⇒ 桶内子序列与原「全表扫描后过滤」的命中序列**逐条同序** ⇒ `candidates` 内容与次序**逐字相同**
    ///   ⇒ 锚点下标、擂台比较次序、留痕全部不变。判据集合一个没动（只是把两条 `int` 比较换成查桶）。
    ///   ⚠ 仅当 `FindMergeableStageBatches` 拿到的正是 `_batchGroupsReuse`（增量缓存那份）时才启用；
    ///     拿到别的字典（`useCache:false` 的试排副本）⇒ 回落到原全量扫描，逐字保留旧行为。
    /// </summary>
    private Dictionary<(int MaterialId, int FactoryId), List<List<FinalTaskDraft>>> _batchGroupsMfIndex => _bg.MfIndex;

    /// <summary>
    /// 2026-10-20 十五刀：`_batchGroupsReuse` 当前对应的**任务表快照**（逐引用），用于判断
    /// 「相邻两批之间任务表是否只是尾部追加」。每项必须与 `scheduledTasks` 同下标**同一实例**。
    /// </summary>
    private List<FinalTaskDraft> _batchGroupsSnapshot => _bg.Snapshot;

    /// <summary>2026-10-20 十五刀：`_batchGroupsSnapshot` 是否有效（`Schedule()` 入口置 `false`）。</summary>
    private bool _batchGroupsSnapshotValid
    {
        get => _bg.SnapshotValid;
        set => _bg.SnapshotValid = value;
    }

    /// <summary>
    /// 2026-10-20 二十七刀：`_batchGroupsSnapshot` 镜像的是**哪一张**任务表（逐引用）。
    ///   修补/增量两条路径都必须确认「当前改的正是快照所镜像的那张表」，否则一律回落整表重建。
    /// </summary>
    private List<FinalTaskDraft>? _batchGroupsSnapshotOwner
    {
        get => _bg.SnapshotOwner;
        set => _bg.SnapshotOwner = value;
    }

    /// <summary>
    /// 2026-10-20 二十八刀：**试排覆盖层**是否开启（`SelectBestBatchPlan` 每个候选各开一次）。
    ///   开启期间允许把试排副本的尾巴临时并进共享批分组索引，回滚见 `RollbackBatchGroupsOverlay`。
    /// </summary>
    private bool _batchGroupsOverlayActive
    {
        get => _bg.OverlayActive;
        set => _bg.OverlayActive = value;
    }

    /// <summary>2026-10-20 二十八刀：覆盖层里「已有键」在追加前的桶长度（回滚 = 截回该长度）。</summary>
    private Dictionary<string, int>? _batchGroupsOverlayCounts
    {
        get => _bg.OverlayCounts;
        set => _bg.OverlayCounts = value;
    }

    /// <summary>2026-10-20 二十八刀：覆盖层里「新建的键」及其 `(物料,工厂)`，回滚时整键删除。</summary>
    private List<(string Key, (int MaterialId, int FactoryId) MfKey)>? _batchGroupsOverlayCreated
    {
        get => _bg.OverlayCreated;
        set => _bg.OverlayCreated = value;
    }

    /// <summary>
    /// 2026-10-27 三十三刀：覆盖层**已经并到副本表的第几个下标**（= 本覆盖层会话内已并入尾巴的右边界）。
    ///   `-1`（或用 `_batchGroupsSnapshot.Count` 表示）= 本会话尚未并过任何尾巴。
    ///   用途：同一次 `RunBatchPlan` 内逐批推进时**只并增量**，不再「先整条退回再整条重并」。
    /// </summary>
    private int _batchGroupsOverlayAppendedTo
    {
        get => _bg.OverlayAppendedTo;
        set => _bg.OverlayAppendedTo = value;
    }

    /// <summary>
    /// 2026-10-27 三十三刀：已并入覆盖层的那段尾巴的**逐引用副本**（长度 = `_batchGroupsOverlayAppendedTo - 快照长度`）。
    ///   用途：复用上一次覆盖层之前，用**逐引用比对**（2.7 ns/条）证明「那段尾巴确实没变」；
    ///   变了就退回整条重并与改前**逐字等价**，绝不带着错误的桶继续算。
    /// </summary>
    private List<FinalTaskDraft>? _batchGroupsOverlayTailRefs
    {
        get => _bg.OverlayTailRefs;
        set => _bg.OverlayTailRefs = value;
    }

    /// <summary>
    /// 执行初始有限产能排程
    /// </summary>
    public InitialScheduleResult Schedule(
        DomainSolveRequest request,
        ConstraintContext constraints,
        CancellationToken cancellationToken = default)
    {
        // 2026-10-20 第五刀：日历升序缓存的生命周期 = 本次 Schedule 调用（本次调用内 constraints.ResourceCalendars 只读）。
        //   同一实例若被复用（当前两处实例化均为「新建即用一次」），换 Run 换日历也不会读到旧缓存。
        _calendarAscendingCache.Clear();

        // 2026-10-20 十五刀：批分组索引缓存的生命周期同上一行 —— 跨 `Schedule()` 调用一律作废。
        _batchGroupsSnapshotValid = false;
        _batchGroupsSnapshotOwner = null;   // 2026-10-20 二十八刀：归属表一并作废
        // 2026-10-27 三十三刀：覆盖层增量状态同属「本次 Schedule 调用」—— 换 Run 一律作废。
        _batchGroupsOverlayActive = false;
        _batchGroupsOverlayAppendedTo = -1;
        _batchGroupsOverlayTailRefs?.Clear();

        // 2026-10-20 十九刀：计数器缓存（见字段注释）。取的是当前作用域那个实例，重载的计数口径与无参版本逐字相同。
        _diag = SolverDiagnostics.Active;

        // 2026-12-02（K07 只读接入，v2.7 §3.2）：默认关闭；开启后只在旧找槽返回 null 时复核统一原语。
        //   ⚠ 本会话**不改变任何判定**：不产 Task、不动占用、不改执行批身份。
        //   CompareAll 模式额外在**成功**时复核，量化新旧差异（供替换决策用证据）。
        _k07ProbeMode = K07ProbeModeOverride
                        ?? K07SlotProbe.ResolveMode(K07ProbeOverride);
        _k07Probe = _k07ProbeMode == K07ProbeMode.Off ? null : new K07ProbeSession();

        // 2026-12-02（K07 生产候选适配器，v2.8 §2.2）：默认走旧路径；仅内部注入可切到统一原语。
        //   ⚠ Off ⇒ 不构造会话、不调原语 ⇒ 程序集行为与热路径**逐字不变**。
        _k07AdapterMode = K07AdapterModeOverride ?? K07AdapterMode.Off;
        _k07Adapter = _k07AdapterMode == K07AdapterMode.Off ? null : new K07AdapterSession();

        var result = new InitialScheduleResult();

        // 2026-10-25：未排原因自报的**本轮快照起点** —— Phase4 Fallback 会重跑本方法，
        //   上一轮的登记不得漏进这一轮（见 `ConstraintContext.Phase2BlockedDetails`）。
        constraints.Phase2BlockedDetails.Clear();

        // 2026-10-19 四次定位：Phase2「循环外准备段」计时（槽 `SchedulePreamble`）。
        //   `BatchPlanTrial` 之外那 31%（16k 档 74,612 ms）必须拆开 —— 本槽量循环外，`LandingRun` 量循环内最大嫌疑。
        //   ⚠ 本计数器为**全 Run 累计**：Phase4 兜底排程（`PhaseFourLocalRepair.cs:614`）也会再调一次本方法，
        //     其耗时同样计入。分析时须扣除 —— 见基准输出里 `RunBatchPlan总次数` 与 `计热点` 的差额口径。
        long swPreamble = SolverDiagnostics.HotspotStart();

        // ── V1_4 NEW-04：**本 Run 唯一**的「新增 Stage 执行批」累计账 ──
        //   生命周期 = 本次 `Schedule` 调用（= 一次 Run）⇒ 同一 Run 内先后形成的 C 桶 Stage 批
        //   在 B-009 门禁上**累计**消费同一 (PI × 物料 × Stage) 的 Stage 自由余额（NEW-04 判词场景：
        //   两条需求 30 / 20、Stage 自由余额 40 ⇒ 逐条过闸但累计 50 越界 ⇒ 必须拦住第二条）。
        //   试排隔离用 `Clone()`；需求未落定时按 `Mark()` / `RollbackTo()` 精确回滚。
        var piStageLedger = new PiStageCommitLedger();

        // ── V1_3 F-03 **接线（2026-10-12 通电）**：B-009 门禁 / B-010 兜底所需的 Stage 输入 ──
        //   `DomainSolveRequest.PiStageQuantityBaselines`（2号位 r13633 投影）→ `(PI 号, 物料ID, StageCode)`
        //   索引。**必须在建库外一次性建**（放进逐需求循环会退化成 O(行集 × 需求数)）。
        //   撞键行由 `BuildPiStageQuantityIndex` 内部**摘除**（裁决 F-02：多行匹配不得静默取一条）。
        //   空 / 缺 ⇒ 空索引 ⇒ `ResolvePiStageContext` 返回 null ⇒ 门禁按「缺 Stage 上下文」显式未满足。
        var piStageIndex = BuildPiStageQuantityIndex(request.PiStageQuantityBaselines, out _);

        // 2026-11-03（纯观测）：登记本 Run 的 PI Stage 上下文**输入规模**，
        //   与 `ResolvePiStageContext` 的分因计数一起，回答「CONTRACT_PENDING 是输入为空还是键没命中」。
        SolverDiagnostics.SetPiStageIndexShape(
            piStageIndex?.Count ?? 0,
            piStageIndex is null
                ? 0
                : piStageIndex.Keys.Select(k => k.PiNo).Distinct(StringComparer.Ordinal).Count());

        // 获取排程方向参数
        var direction = request.StrategySnapshot.Parameters.SchedulingDirection;

        // P1-02（StageOverlap）：读冻结大工艺重叠参数（AllowOverlap 开关 + TransferBatchQty 转运批量）
        var stageOverlap = request.StrategySnapshot.SolverStrategy.StageOverlap;

        // ── 2026-12-02（AE-005 / O-049 冻结红线）：**V1 全局不允许 Stage 部分重叠 / Transfer Batch 提前放行** ──
        //   冻结逐字：「V1全局`AllowOverlap=false`，上游Stage整批完成后方可依合法有向关系交接；
        //   Stage Overlap/Transfer Batch提前放行不属于可开启能力」。
        //   ⇒ 即使输入带 `AllowOverlap=true`，Solver 也**不得据此放宽**（不产部分重叠、不提前放行下游）；
        //     本次按 `false` 求解并留痕。**不改入参对象本身**（新建副本，避免污染调用方共享快照）。
        if (stageOverlap is { AllowOverlap: true })
        {
            constraints.TraceNotes.Add(new SolveTraceNote
            {
                Key = "(p2-stage-overlap)",
                ReasonCode = "STAGE_OVERLAP_FORCED_OFF",
                Level = "Warning",
                Message = "输入 `StrategySnapshot.SolverStrategy.StageOverlap.AllowOverlap=true`；"
                        + "AE-005/O-049 冻结规定 V1 全局不允许 Stage 部分重叠 / Transfer Batch 提前放行 "
                        + "⇒ 本次按 `AllowOverlap=false` 求解（Stage 整批串行），未按输入开关放宽。"
            });
            stageOverlap = new StageOverlapParams
            {
                AllowOverlap = false,
                TransferBatchQty = stageOverlap.TransferBatchQty,
                ThresholdQty = stageOverlap.ThresholdQty,
                ThresholdPercent = stageOverlap.ThresholdPercent
            };
        }

        // P1-02（OnTimeTarget，0号位 20260916 裁决）：整单按期率是冻结的 Level 2 目标——TargetPercent 是「整单按期率保护门槛」而非权重，
        // 达标前禁止 Setup/WIP/利用率等次级目标反压；IsPrimaryObjective 在 V1 恒按 true 语义、不用于开关目标层级。
        // ⚠ 2026-10-26 **撤回本处原口径**：原文写「以 RequiredAvailableTime（EDD）排序作为『先保按期』的贪心近似」，
        //   该需求间重排已按 2号位 2026-10-26 件 §2.4 删除。依据：01 v1.14 `:527`／`:548`（「有序规则段 → 第一命中 →
        //   段内排序」「需求排序由2号位主流程执行，规则由3号位配置」）＋ 06 v1.40 `:435` 红线（「1号位不得重新做
        //   Demand排序或Pegging」）。⇒ 我方只拿 2号位 给的次序进求解，**不按交期把需求整体重排**；
        //   「先保按期」靠单条需求**内部**的候选比较（Phase4/Phase5），不是改需求之间的先后。
        //   精确的「达标门槛 → 次级优化」候选比较语义仍留待候选方案比较框架引入后消费。

        // P0-07修复：构建锁定任务的DraftId集合，用于排除已固定的需求
        // P1-07：复合键 (DraftId, OperationCode)，提取 DraftId 去重。
        var lockedDraftIds = new HashSet<string>(constraints.LockedTasks.Keys.Select(k => k.DraftId));

        // 跨物料时序硬约束（任务喂任务，方案A）：子先父后分层遍历。
        //
        // ── 2026-11-14（用户裁决）：成环**不再整域技术失败** ──
        //   冻结依据：`06 v1.42:498`「无根据不得一律使整个 Domain 失败」；
        //             `01 v1.16:1446`／`03 v2.2:375`／`10 v2.1:31`「受影响需求局部未排，其余合法需求不受牵连」。
        //   改法：只把**卡在环上**的需求（Phase1 记的 `CrossMaterialCycleKeys`）记未排 + 留技术因；
        //         `CrossMaterialOrder` 本就只含 Kahn 处理过的节点 ⇒ 环上需求不进排程循环，其余照常。
        //   唯一保留整域失败的情形：环把**全部**需求都吞了 —— 那时不存在「其余合法需求」，
        //         仍属输入不可用，照旧判技术失败（避免把「全空」当成合法空计划往下走）。
        if (constraints.CrossMaterialHasCycle
            && constraints.CrossMaterialCycleKeys.Count >= request.LogicalProductionDemands.Count)
        {
            result.TechnicalFailure = true;
            result.TechnicalFailureReason = "跨物料 BOM 依赖存在环，且覆盖全部需求（无其余合法需求可排）";
            return result;
        }

        if (constraints.CrossMaterialHasCycle)
        {
            foreach (var cycleKey in constraints.CrossMaterialCycleKeys)
            {
                result.UnscheduledDemandKeys.Add(cycleKey);
                RecordPhase2Block(constraints, cycleKey,
                    Phase2BlockCodes.CrossMaterialCycle,
                    Phase2BlockCodes.CrossMaterialCycle,
                    Phase2BlockEvidence.FactInput,
                    "Phase2 出口=P2_CROSS_MATERIAL_CYCLE：该需求处在跨物料依赖环上（子件→父件成环），"
                    + "本需求不排；环外需求照常排程。属技术性原因，非业务短缺，不写入 15 码业务原因。");
            }
        }

        // 按跨物料分层顺序排序（子层先、父层后，层内按 DemandSequence）；无跨物料关系时等价于旧平铺。
        var demandByKey = request.LogicalProductionDemands
            .ToDictionary(d => d.LogicalDemandKey);

        // 2026-11-25（A31③）：逐需求取链索引，**每轮建一次**（5 处消费共用，避免 per-demand 重建）。
        var chainIndex = DemandChainResolver.BuildIndex(request);

        List<LogicalProductionDemand> sortedDemands;
        if (constraints.CrossMaterialOrder.Count > 0)
        {
            sortedDemands = constraints.CrossMaterialOrder
                .Select(key => demandByKey.GetValueOrDefault(key))
                .Where(d => d != null)
                .ToList()!;
        }
        else
        {
            // ── 2026-10-26：原「始终按交期（EDD）优先排序」**已删**（2号位 2026-10-26 件 §2.4 第 1 笔）──
            //   依据：01 v1.14 `:527`／`:548` ＋ 06 v1.40 `:435`「1号位不得重新做Demand排序或Pegging」。
            //   **本分支按构造不可达**：`CrossMaterialOrder` 的两条出口都按 `LogicalProductionDemands` 1:1 填满 ——
            //   `PhaseOneConstraintBuilder.cs:1039`（无 link ⇒ 按 DemandSequence 平铺）与 `:1161`·`:1166`（DAG 拍平），
            //   且 BOM 依赖环已在上面 `:219-224` 先判技术失败返回 ⇒ 走到这里只可能是 **0 条需求**。
            //   保留它只为「万一上游漏填也不空跑」：按上游给定顺序原样处理，**不再做任何重排**（连 DemandSequence 也不排）。
            sortedDemands = request.LogicalProductionDemands.ToList();
        }

        // P0-08：同 PI 连续份额先于自由份额。稳定重排，仅在同 PI 组内把连续份额移到自由份额之前，
        // 跨 PI 相对顺序按「该 PI 首次出现位置」保持，避免破坏跨物料父子拓扑序。
        sortedDemands = OrderContinuityFirst(sortedDemands);

        // 2026-11-09：一次性统计**需求侧** PI 填充率（纯观测）。用途：把「PI 缺失」到底是
        //   「输入没填」还是「查表失败」分开，不拿推断当证据。
        SolverDiagnostics.SetPiFill(
            sortedDemands.Count,
            sortedDemands.Count(d => !string.IsNullOrWhiteSpace(d.ProductionInstructionNo)));

        // 2026-11-09：PI 审计（仅在分桶画像开启时执行一次；关闭时零开销）。
        //   质疑点：78.9% 的需求没有 PI 这个数只有一个来源 ⇒ 用「不同 PI 个数 / 是否被共享 / 原值样例」
        //   做独立交叉验证。若 distinct ≈ present，则 PI 是一需求一值的伪键，"同 PI 合批"在数据上不成立。
        if (Phase2WindowProfiler.IsEnabled)
        {
            var lines = new List<string>();
            long total = sortedDemands.Count;
            long present = sortedDemands.Count(d => !string.IsNullOrWhiteSpace(d.ProductionInstructionNo));
            lines.Add($"demand_total={total}");
            lines.Add($"demand_with_pi={present}");
            lines.Add($"demand_without_pi={total - present}");

            var piCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            var piSamples = new List<string>(8);
            foreach (var d in sortedDemands)
            {
                var pi = d.ProductionInstructionNo;
                if (string.IsNullOrWhiteSpace(pi)) continue;
                piCounts.TryGetValue(pi, out var cnt);
                piCounts[pi] = cnt + 1;
                if (piSamples.Count < 5) piSamples.Add(pi);
            }

            long multi = 0;
            long maxPer = 0;
            foreach (var kv in piCounts)
            {
                if (kv.Value > 1) multi++;
                if (kv.Value > maxPer) maxPer = kv.Value;
            }

            lines.Add($"distinct_pi_values={piCounts.Count}");
            lines.Add($"pi_shared_by_more_than_one_demand={multi}");
            lines.Add($"max_demands_per_single_pi={maxPer}");
            for (var i = 0; i < piSamples.Count; i++) lines.Add($"sample[{i}]={piSamples[i]}");

            void DumpSide(string tag, Func<LogicalProductionDemand, bool> pick)
            {
                var set = sortedDemands.Where(pick).ToList();
                lines.Add($"[{tag}] count={set.Count}"
                    + $" | IsContinuation={set.Count(d => d.IsContinuation)}"
                    + $" | IsRootDemand={set.Count(d => d.IsRootDemand)}"
                    + $" | hasOrderId={set.Count(d => d.OrderId is not null)}"
                    + $" | hasBomNo={set.Count(d => !string.IsNullOrWhiteSpace(d.BomNo))}"
                    + $" | hasRequestDetailId={set.Count(d => d.RequestDetailId is not null)}"
                    + $" | hasContinuationKey={set.Count(d => !string.IsNullOrWhiteSpace(d.ContinuationKey))}");
            }

            DumpSide("with_pi", d => !string.IsNullOrWhiteSpace(d.ProductionInstructionNo));
            DumpSide("without_pi", d => string.IsNullOrWhiteSpace(d.ProductionInstructionNo));

            foreach (var g in sortedDemands
                         .Where(d => string.IsNullOrWhiteSpace(d.ProductionInstructionNo))
                         .GroupBy(d => d.StartStageCode ?? "(null)")
                         .OrderByDescending(g => g.Count())
                         .Take(12))
            {
                lines.Add($"without_pi_start_stage[{g.Key}]={g.Count()}");
            }

            foreach (var g in sortedDemands
                         .Where(d => !string.IsNullOrWhiteSpace(d.ProductionInstructionNo))
                         .GroupBy(d => d.StartStageCode ?? "(null)")
                         .OrderByDescending(g => g.Count())
                         .Take(12))
            {
                lines.Add($"with_pi_start_stage[{g.Key}]={g.Count()}");
            }

            // ── A1 / B1（0号位《BOM采购/内制纠偏…指令》）：输入边界与去重口径 ──
            lines.Add($"lpd_raw_count={request.LogicalProductionDemands.Count}");
            lines.Add($"lpd_distinct_LogicalDemandKey={request.LogicalProductionDemands.Select(d => d.LogicalDemandKey).Distinct(StringComparer.Ordinal).Count()}");
            lines.Add($"allocation_lineage_count={request.AllocationLineage?.Count ?? 0}");
            lines.Add($"material_constraints_slices={request.MaterialConstraints?.Count ?? 0}");
            lines.Add($"material_requirement_links={request.MaterialRequirementLinks?.Count ?? 0}");
            lines.Add($"pi_remaining_facts={request.PiRemainingFacts?.Count ?? 0}");
            lines.Add($"pi_stage_quantity_baselines={request.PiStageQuantityBaselines?.Count ?? 0}");

            var auditWithPi = sortedDemands.Where(d => !string.IsNullOrWhiteSpace(d.ProductionInstructionNo)).ToList();
            var auditNoPi = sortedDemands.Where(d => string.IsNullOrWhiteSpace(d.ProductionInstructionNo)).ToList();
            lines.Add($"[qty] with_pi_NetOutputQty={auditWithPi.Sum(d => d.NetOutputQty)} planned_process_qty={auditWithPi.Sum(d => d.PlannedProcessQty)}");
            lines.Add($"[qty] without_pi_NetOutputQty={auditNoPi.Sum(d => d.NetOutputQty)} planned_process_qty={auditNoPi.Sum(d => d.PlannedProcessQty)}");
            lines.Add($"[grid] with_pi_root={auditWithPi.Count(d => d.IsRootDemand)} with_pi_nonroot={auditWithPi.Count(d => !d.IsRootDemand)}"
                + $" no_pi_root={auditNoPi.Count(d => d.IsRootDemand)} no_pi_nonroot={auditNoPi.Count(d => !d.IsRootDemand)}");

            Phase2WindowProfiler.WritePiAuditReport(lines);
        }

        // 资源占用追踪：ResourceId → 已占用时间窗列表
        var resourceOccupancy = InitializeResourceOccupancy(request.Resources, constraints);
        // 键集基线只拍一次（键集恒定的三条码证见 `_occupancyBaselineResourceIds` 注释）。
        _occupancyBaselineResourceIds = resourceOccupancy.Keys.ToHashSet();

        // P0-07修复：先将锁定任务直接继承为FinalTask（原地保留）
        // 第8轮P0-01修复：使用LockedQuantity和Stage/Operation，不再写空字符串
        // 2026-10-07 P0-01 二次整改（0号位 审核）：**禁止再硬编码 RouteCode="DEFAULT" / PathId=1**。
        //   锁定任务经 (StageCode, OperationCode) 反查真实路径身份；
        //   图缺失 / 节点缺失 ⇒ **Fail Closed**（不产 Task、不编造伪身份、不猜 Path，见下方 Q-3 注释）。
        foreach (var lockedTask in constraints.LockedTasks.Values)
        {
            // 从对应的Demand获取数量、物料等信息
            var demand = request.LogicalProductionDemands
                .FirstOrDefault(d => d.LogicalDemandKey == lockedTask.DraftId);

            // 真实路径身份反查（v1.6 §1：业务真值 RouteCode/PathId 必须真实，禁 DEFAULT/1）：
            //   (StageCode, OperationCode) → OperationNode。
            //   · 需求自带固定路径（A/B 桶，v1.6 `:26`）⇒ 用**该固定路径**的图解析（Path-aware）；
            //   · 无固定路径 ⇒ 回落 `TryGetSingleRoutingGraph`（**仅单路径物料可用**；多路径时该方法
            //     返回 false ⇒ 身份保持 null，**不猜**）。
            //   ⚠ 正式载体（ExecutionConstraint 补 RouteCode/PathId）**尚未冻结**（v1.6 未列此字段）
            //     ⇒ 本号位不造字段。多路径 + 无固定路径的锁定任务解不出身份 ⇒ **Fail Closed**
            //     （记入 `UnscheduledDemandKeys`、不产 Task），**不回传 null 伪身份**。
            string? lockedRouteCode = null;
            long? lockedPathId = null;
            RoutingGraph? lockedGraph = null;
            if (demand != null)
            {
                if (!string.IsNullOrEmpty(demand.RouteCode) || demand.PathId is not null)
                {
                    constraints.TryGetRoutingGraph(demand.MaterialId, demand.RouteCode, demand.PathId, out lockedGraph);
                }
                else
                {
                    constraints.TryGetSingleRoutingGraph(demand.MaterialId, out lockedGraph);
                }
            }

            OperationNode? lockedNode = null;
            if (lockedGraph != null)
            {
                lockedGraph.Operations.TryGetValue(
                    OperationNodeKey.Of(lockedTask.StageCode, lockedTask.OperationCode), out lockedNode);
            }

            // Q-3 Fail Closed（0号位 2026-10-07 裁决 Q-3 `:186`：「Route/Path 缺失时应 Fail Closed 或
            //   进入明确异常，**不得跨 Path 寻找替代节点**」；同件职责表 `:357`：「A/B 固定 Route/Path …
            //   **缺值 Fail Closed**」）：
            //   锁定任务按 A/B「固定真实 RouteCode/PathId」语义处理 —— 必须能解出**真实**路径身份才产出
            //   FinalTask。解不出身份（图缺失 / 节点缺失 / 需求缺失）⇒ **不产伪身份 Task**，明确记为未排程
            //   （与需求级 Fail Closed 同一口径：`UnscheduledDemandKeys` + 不产 Task），
            //   **不得**回退 `TryGetSingleRoutingGraph` 猜唯一 Path、**不得**跨 Path 找替代节点。
            // ── R2-F ① 补充（0号位 2026-10-14 第七轮 §八.2a）：**模式越域的候选 Path 不得产出任何 Task** ──
            //   锁定任务若落在一条被**整条排除**的候选 Path 上（Phase1 置 <see cref="RoutingGraph.IsOperationPlanningModeInvalid"/>），
            //   同样**不产 Task** —— 走本分支既有出口（记 `UnscheduledDemandKeys` + `continue`），
            //   **不**回落该非法 Path 的图继续排。
            //   ⚠ 与下方「身份不可恢复」的区别：此处 Path/节点**都在**（身份可恢复），被否掉的是**该 Path 的合法性**
            //     ⇒ 只记未排 + 由 Phase1 的 **Error 级输入契约 Issue** 承载，**不**置 `TechnicalFailure`
            //     （置了会把整个 Domain 的 `Success` 打成 false —— 正是 §八.2a 判为「本次证据推不出」的那种传播）。
            if (lockedNode == null || lockedGraph is { IsOperationPlanningModeInvalid: true })
            {
                result.UnscheduledDemandKeys.Add(lockedTask.DraftId);

                // ── P0-01（0号位 2026-10-09 第三轮复审 §二）：**区分两类失败，阻断假成功** ──
                //   · 「普通业务无法排下」（产能/日历/物料确实不足）⇒ 只记 `UnscheduledDemandKeys`，
                //     属**业务结果**，Success 仍可为 true；
                //   · 「**已有已锁定执行 Task 身份不可恢复**」= 锁定任务（既成事实锚点）在本次输入里
                //     解不出真实 RouteCode/PathId（图缺失 / 节点缺失 / 对应需求缺失）⇒ 这是**输入完整性
                //     问题**，不是业务结果 ⇒ 必须经**既有技术失败载体**上报。
                //   ⚠ 否则会出现复审点名的「**无锁定 Task、却 Success=true**」假成功：
                //     `PhaseFiveCompression.cs` 的 `Success = !technicalFailure` **只看本标志**
                //     （一般业务 Unscheduled 不会使其为 false）。
                //   ⚠ 只**复用**既有载体（`TechnicalFailure` / `TechnicalFailureReason`，与 `:46`/`:354` 同口径），
                //     **不新增**数据库字段、**不自造** ReasonCode 枚举；真实 Route/Path 输入由 2号位 保证
                //     （复审 §二 P0-01 明文：「由2号位保证真实Route/Path输入，不需1号位新增数据库字段」）。
                // R2-F ①（第七轮 §八.2a）：**模式越域**是另一类输入问题（该候选 Path 整体不合法），
                //   而身份**可**恢复 ⇒ **不**并入 `TechnicalFailure`（理由见本分支上方说明）。
                if (lockedNode == null)
                {
                    var identityGap = lockedGraph is null
                        ? "Route/Path 图缺失"
                        : "图中无该 (StageCode, OperationCode) 节点";
                    var identityFailure =
                        $"锁定执行Task身份不可恢复：DraftId={lockedTask.DraftId}, "
                        + $"MaterialId={(demand is null ? "(对应需求缺失)" : demand.MaterialId.ToString())}, "
                        + $"StageCode={lockedTask.StageCode}, OperationCode={lockedTask.OperationCode}（{identityGap}）";
                    result.TechnicalFailure = true;
                    result.TechnicalFailureReason = string.IsNullOrEmpty(result.TechnicalFailureReason)
                        ? identityFailure
                        : result.TechnicalFailureReason + "；" + identityFailure;
                }

                continue;
            }

            lockedRouteCode = lockedNode.RouteCode;
            lockedPathId = lockedNode.PathId;

            var inheritedTask = new FinalTaskDraft
            {
                FinalDraftId = Guid.NewGuid().ToString(),
                SourceDraftId = lockedTask.DraftId,
                MaterialId = demand?.MaterialId ?? 0,
                FactoryId = demand?.FactoryId ?? 0,
                StageCode = lockedTask.StageCode ?? string.Empty,
                OperationCode = lockedTask.OperationCode ?? string.Empty,
                TaskType = "PRODUCTION", // P0-16修复：锁定任务仍是生产Task，不是ConstraintType
                ResourceId = lockedTask.ResourceId,
                ResourceCode = GetResourceCode(lockedTask.ResourceId, constraints),
                // P0-01 整改：真实路径身份取自 OperationNode（非空 string/int）；反查失败已由上方 Fail-Closed 分支拦截（不产 Task）⇒ 本处恒非 null，不回落 DEFAULT/1
                RouteCode = lockedRouteCode,
                PathId = lockedPathId,
                Quantity = lockedTask.LockedNetOutputQty ?? lockedTask.LockedQuantity ?? demand?.NetOutputQty ?? 0m,
                PlannedProcessQty = lockedTask.LockedPlannedProcessQty ?? lockedTask.LockedQuantity ?? demand?.PlannedProcessQty ?? 0m,
                UOM = demand?.UOM ?? string.Empty,
                PlannedStartTime = lockedTask.LockedStart,
                PlannedEndTime = lockedTask.LockedEnd,
                // ── Duration-1（1号位 2026-10-26 回执 §六「第 2 类」中的例外）：**锁定继承 Task 不给值** ──
                //   口径 = `StandardDuration × PlannedProcessQty ÷ CapacityFactor`；本类是 MES **既成事实锚点**：
                //   起止为给定值、`SetupTime` 恒 0（下一行），没有标准工时解析链可依 ⇒ 重算会与锁定窗自相矛盾。
                //   锁定窗是否含跨日历中断亦**无法证明** ⇒ **不编值**，保持 null。
                //   消费侧按契约回落 `PlannedEnd − PlannedStart` 并计数 —— **该计数在本类上非 0 属预期，不是漏拷**。
                //   另：本路径**并非零产出** —— `request.ExecutionConstraints` 由 2号位 T-04 锚点投影装载
                //   （`PeggingOrchestrator.BuildAnchorPayloadAsync`），早退只有两条：① 非 Candidate；② 无 `BasePlanVersionId`。
                //   夜间 FULL 路径因 `BasePlanVersionId` 恒 null 而早退；**Candidate 增量 Run 上会真的产出锁定 Task**
                //   ⇒ 该缺值计数在 Candidate Run 上非 0 属预期，不是漏拷。
                EffectiveProcessMinutes = null,
                SetupTime = 0m,
                SetupSource = null,   // SetupSource 填充：锁定继承任务无 1号位 Setup 解析来源 → null（2号位 落库留空）
                Priority = demand?.DemandSequence ?? 0,
                IsVirtual = false,
                // ⚠ ExecutionLockId **恒为 null**（2026-10-12 就地更正；原注「TODO: 关联ExecutionConstraint.Id」误导）：
                //   ① 全仓**零生成点** —— 本处是**唯一**赋值点，其余（`PhaseFourLocalRepair.cs:365`、
                //      `PhaseFiveCompression.cs:758` / `:1339`）都只是逐字段**拷贝**上游值 ⇒ 该列在输出 DTO 上恒 null。
                //   ② 「关联 `ExecutionConstraint.Id`」**当前不可实现** —— `ExecutionConstraint`（`Core/Dto/
                //      DomainSolveRequest.cs:351`）**没有 `Id` 字段**（只有 `DraftId` / `TaskKey` / `ResourceId` /
                //      锁定起止 / 数量）⇒ 原 TODO 指向一个**不存在的字段**。
                //   ③ 生产侧 `request.ExecutionConstraints` **恒空**（`PeggingOrchestrator.cs:403-406`
                //      「当前锚点机制未建……故预留为空」）⇒ 即便将来加了 `Id`，也无从关联。
                //   归属：该列**及其载体**的去留（接上正式载体 / 从 DTO 摘除）属 **2号位 辖区**，已登记在我方
                //   2026-09-28 回执《APS_V1_批量与正倒排联合裁决…》§四「旧逻辑」表 —— **本号位本次不动**。
                ExecutionLockId = null,
                // v1.6 §1：FinalTask 一律原样回传 ContinuationKey；路径身份可解出时才生成执行批键
                //（与上方「不编造 RouteCode/PathId」同口径 —— 解不出身份就不给批键，不留伪真值）。
                // P0-02 后键域改为 (需求键, 批序号)：无真实 Path ⇒ 该 Task 不构成「一条完整 Path 的执行批」
                // ⇒ 仍不给批键（守卫理由由「身份反推」改为「无完整 Path 不构成执行批」，语义更贴合冻结口径）。
                ContinuationKey = demand?.ContinuationKey,
                ExecutionBatchDraftKey = lockedPathId is null
                    ? null
                    : ExecutionBatchKey(lockedTask.DraftId)
            };
            result.ScheduledTasks.Add(inheritedTask);
        }

        // P1-02 item1 接线（阶段二）：产品时间线以继承的锁定 Task 重置种子（它们是可追溯上一产品，v1.2 §14.3）。
        // Schedule 每次进入都重置——Phase4 Fallback 重跑本方法时避免重复累计。
        constraints.ProductTimeline = ResourceProductTimeline.FromTasks(result.ScheduledTasks);

        // P0-08：记录各 PI 连续份额的完成时间，供同 PI 自由份额做「不得早于连续份额」的时间下界。
        // 先登记已锁定的连续份额（原地继承，不参与后续排程循环）。
        var continuityCompletionByPI = new Dictionary<string, DateTime>();
        foreach (var lockedTask in constraints.LockedTasks.Values)
        {
            var lockedDemand = request.LogicalProductionDemands
                .FirstOrDefault(d => d.LogicalDemandKey == lockedTask.DraftId);
            if (lockedDemand?.IsContinuation == true && !string.IsNullOrEmpty(lockedDemand.ProductionInstructionNo))
            {
                var pi = lockedDemand.ProductionInstructionNo!;
                if (!continuityCompletionByPI.TryGetValue(pi, out var existing) || lockedTask.LockedEnd > existing)
                    continuityCompletionByPI[pi] = lockedTask.LockedEnd;
            }
        }

        // 逐个需求排程
        // 第4轮Merge修复：记录Demand到Task的份额追溯，支持合批
        var allocationTaskShare = new Dictionary<string, List<(string DemandKey, decimal ShareQty)>>();

        // 跨物料时序（块3/块4）：记录每个已排需求的最晚完成时间，供父件取子件完成时间作为动态物料下界。
        var demandCompletion = new Dictionary<string, DateTime>();
        // 2026-11-26（0号位 v1.8 §2.1）：该需求**已合法落定的净产出总量**（供父件做数量门禁）。
        //   · 全部批落定 ⇒ 需求自身 `NetOutputQty`；
        //   · 部分落定（有 Task 但后续批失败）⇒ **已落定批的 NetOutputQty 之和**（不是全部 Q）。
        //   父件只有在「时间可得 且 该子件落定量 ≥ 本边需求量」时才允许排；否则保留真实未满足量。
        var demandLandedNet = new Dictionary<string, decimal>(StringComparer.Ordinal);

        // 2026-10-19 四次定位：准备段到此收口（槽 `SchedulePreamble`）。
        SolverDiagnostics.HotspotEnd(swPreamble, SolverDiagnostics.Hotspot.SchedulePreamble);

        // ── 2026-10-25 运行中进度探针（2号位《单域可复现样本》§7.2）──
        //   外部线程轮询 `SolverDiagnostics.LiveCounters` 即可读到「Phase2 处理到第几条 / 共几条」。
        //   ⚠ 不是 `Active`（那是 `AsyncLocal`，跨线程读不到；本类内部用的是它）。
        //   纯观测，不参与任何业务判定。
        SolverDiagnostics.SetPhase2DemandTotal(sortedDemands.Count);
        int phase2Processed = 0;

        // ── 2026-11-02｜`P2_CHILD_UNAVAILABLE` 归因观测（**纯观测**，不参与任何判定）──────────────
        //   PV 999329（FAMILY_X）实测：这个出口占「Phase 2 初始排程失败」量的 **81%**（5,783 行 /
        //   537,184.11 单位），但原报文只说「子件未排成功」，分不出三种责任方完全不同的情况：
        //     A 已失败  —— 子件已处理过且判了未排 ⇒ 真连坐，根因在子件自己的出口；
        //     B 未轮到  —— 子件是本请求的需求，却**既没排上也没判未排** ⇒ 拓扑序被破坏（**我方缺陷**）；
        //     C 悬空键  —— 子件键根本不在本请求的需求集里 ⇒ 上游 pegging 给了悬空键（**上游问题**）。
        //   只把分类写进 `SolveTraceNote.Message`（既有对外载体），**不新增字段、不改 Success、不改排程结果**。
        //   `UnscheduledDemandKeys` 在本方法内只追加 ⇒ 用「已吸收下标」增量同步，避免 O(父件×未排数)。
        var unschedSoFar = new HashSet<string>(StringComparer.Ordinal);
        int unschedAbsorbed = 0;

        // ── 2026-11-04｜**StageTiming 预计完成时间接入父件时间链**（0号位 回执 §一／§二／§五）──
        //   0号位 逐字（《未命名的Markdown文件 (5).md》§一）：
        //     「APS是未来生产计划系统，**不能以子件尚未实际生产完成作为拒绝父件未来排程的理由**。
        //      对于合法无Routing Stage，按现行冻结规则形成的 StageTimingNode 预计完成时间，
        //      应参与后续 Stage 及父子件之间的计划时间约束计算。」
        //   原缺陷：父件只认 `demandCompletion`（仅「真产出 Task」的需求才有条目），
        //     而 StageTiming 完成时间要到 Phase5 才算 ⇒ **时间链断开**，父件必然连坐。
        //   修法：在需求循环**之前**用 `StageTimingNodeBuilder.Build(空任务集)` 预计算一次，
        //     取「无末端 Task 且有时间段」= 纯无 Routing 的**合法时间约束**作父件下界回退。
        //   ⚠ 只复用既有实现，**不自造第二套 LT 累加**（0号位 §一「不指定必须使用某个内部字典或简单累加LT」）。
        //   ⚠ 有 Routing 却没有末端 Task 的支路 `StageTimings` 为空 ⇒ 自动被排除，**不会**当合法时间用。
        // ⛔ **2026-11-04 回滚**：本预计算在 r18 实测把 `MISSING_PRODUCTION_DEPARTMENT_CONTEXT`
        //   从 2,178 条炸到 **35,818 条**（全量 40,552），FinalTask 归零、无任何 ErrorMessage。
        //   输入载荷与 r17 逐项相同（需求 40,552／资源 22,659／日历槽 6,039,543／路由工序 48,256）
        //   ⇒ 确认是本次调用污染了 `constraints` 状态，不是数据变化。
        //   在查清 `StageTimingNodeBuilder.Build` 到底改了什么之前，**保持关闭**（传 null = 旧行为）。
        // ⛔ 2026-11-04 关闭（甲案）：r18 实测本预计算把 MISSING_PRODUCTION_DEPARTMENT_CONTEXT
        //   从 2,178 炸到 35,818、FinalTask 归零。原因未查清前**不进主线**。
        // ── 2026-11-21：改成**受控开关**（当时默认关闭、零行为变更），用于小域 A/B 复现 r18。
        //   复现方法：`APS_P2_STAGETIMING_FLOOR=1` 时启用；同一入参跑「关/开」两轮对比未排与 Task 数。
        //   `BuildLeadTimeOnlyCompletion` 已自带 TraceNotes 回滚（见其注释），因此 r18 的爆炸**不是**
        //   注记重复导致 —— 真因仍需以两轮实测定位，不以推测代替证据。
        //
        // ── 2026-11-24 **默认启用**（CF-T 功能补全；0号位 §A.4「合法无 Routing 的 Stage 独立计时，
        //    可传播其合法时间」）──
        //   为什么现在必须开：O-009 把 7,932 条需求放行为「仅计时、不产 Task」后，其父件取
        //     `demandCompletion` 永远无条目 ⇒ 实测 FRL **12,039 个父件**被判 `P2_CHILD_UNAVAILABLE`
        //     且归因成「未轮到」。不开这一项，O-009 的放行等于把连坐从子件转嫁给父件。
        //   红线仍守：本表只收「**无末端 Task 且有 StageTimings**」的合法时间约束；有 Routing 却未排下
        //     的支路，其候选口径提前期已被 `StageTimingNodeBuilder` 抑制 ⇒ 不进本表（不会假齐料）。
        //   ⚠ **未证事项（如实登记）**：2026-11-04 r18 打开时曾出现 `MISSING_PRODUCTION_DEPARTMENT_CONTEXT`
        //     由 2,178 炸到 35,818、FinalTask 归零，真因至今未查清。本次按 0号位 功能优先要求先开，
        //     **同输入对拍验证尚未执行**；一旦出现同类爆炸，用 `APS_P2_STAGETIMING_FLOOR=0` 即可回滚到旧行为。
        var leadTimeOnlyCompletion = Environment.GetEnvironmentVariable("APS_P2_STAGETIMING_FLOOR") == "0"
            ? null
            : (IReadOnlyDictionary<string, LeadTimeOnlyAvailability>?)BuildLeadTimeOnlyCompletion(request, constraints);

        // ── 2026-11-24 CF-T（0号位 §一.4「`P2_CHILD_UNAVAILABLE` 必须溯到每条最早阻断，
        //   **不能只出父件失败码**」）──
        //   旧判定把「不在 `UnscheduledDemandKeys` 里」一律当成**未轮到**；O-009 放行的
        //   「仅计时、不产 Task、也不登记未排」需求恰好同样不在该集合 ⇒ 实测 FRL 12,039 个父件
        //   的「未轮到」样例子件 **100%** 是这类已放行需求（1,809/1,809），纯属**假分类**。
        //   本集合只用于**归因文案**，不参与任何判定。
        var processedDemandKeys = new HashSet<string>(StringComparer.Ordinal);

        // 2026-12-04（v2.16 §3）：共享供给台账的回落留痕去重（纯诊断）。
        var sharedSupplyFallbackReported = new HashSet<string>(StringComparer.Ordinal);

        // 2026-12-02（v2.8 §3 Q11）：多父不重复消费 —— 本 Run 内「每个子件已被父件承诺的逐边必要量」累计。
        //   仅在 `EnforceCrossMaterialQuantityGate` 开启时被读写；关闭时恒为空字典、零影响。
        var childConsumedByParents = new Dictionary<string, decimal>(StringComparer.Ordinal);

        foreach (var demand in sortedDemands)
        {
            // 2026-12-10：单需求剖析（慢需求落盘，定位「Phase2 为什么慢」到底慢在哪一条、哪个热点）。
            using var _phase2DemandScope = Phase2DemandProfiler.Enter(demand, constraints);

            processedDemandKeys.Add(demand.LogicalDemandKey);
            SolverDiagnostics.SetPhase2DemandProgress(++phase2Processed);
            SolveProgressReporter.ReportDemandProgress(phase2Processed, sortedDemands.Count);
            // 2026-11-09 Step 1（专家 Q3/Q4）：低频分桶画像。未设 `APS_P2_BUCKET_CSV` 时第一行即返回（零成本）。
            Phase2WindowProfiler.Tick(phase2Processed);

            // 2026-10-26 取消支持（2号位《PV190 第二次现场》§6.3-4）：**粒度＝一条需求**。
            //   放在这里而不是内层找槽循环：内层是超热路径，进内层检查的代价必须先量；
            //   而「卡在单条需求内部」这一情形本处确实停不下来 —— 如实写在回执里，不假装已修。
            cancellationToken.ThrowIfCancellationRequested();

            // B-1（0号位 2026-09-29 裁决 §2.3）：StageSeq 全序冲突的物料
            // **不生成可能顺序错误的正式计划** —— 直接置 Unscheduled（Reason 由 Phase5 补 STAGE_SEQUENCE_CONFLICT）。
            // 注意：此处不删 Routing（Routing 本身合法，问题在 StagePath 数据），只拒绝出计划。
            if (constraints.StageSequenceConflictMaterialIds.Contains(demand.MaterialId))
            {
                result.UnscheduledDemandKeys.Add(demand.LogicalDemandKey);
                // ⚠ 此处**不登记** `Phase2BlockedDetails`：Phase5 的 `IsStageSequenceConflict`
                //   查的就是同一个 `constraints.StageSequenceConflictMaterialIds` ⇒ 出口**必然**
                //   落到具体码 `STAGE_SEQUENCE_CONFLICT`，不走泛化 `else` ⇒ 登记的正文永远读不到（死文本）。
                continue;
            }

            // 第8轮P0-01修复：部分数量冻结处理
            // 第9轮P0-01完整闭环：真正减掉锁定数量，只排剩余份额
            // 如果该Demand有锁定任务，检查锁定数量：
            // - 锁定数量 >= Demand总量：完全锁定，跳过
            // - 锁定数量 < Demand总量：部分锁定，只排剩余部分
            LogicalProductionDemand actualDemand = demand;

            if (lockedDraftIds.Contains(demand.LogicalDemandKey))
            {
                // P1-07：同 LogicalDemand 可有多操作锚点（多 ExecutionConstraint），
                // 按复合键 (DraftId, StageCode, OperationCode) 聚合该需求所有锁定任务的锁定数量
                //   （P0-02：键域含 StageCode —— 工序身份 = StageCode + OperationCode，不得假设 OperationCode 全局唯一）。
                var demandLockedTasks = constraints.LockedTasks.Values
                    .Where(t => t.DraftId == demand.LogicalDemandKey)
                    .ToList();

                // ── P0-03（0号位 2026-10-09《APS_V1_2_20261009.md》§三）：**不得按锁定记录条数求和** ──
                //   同一 LogicalDemand 下的多条锁定记录（P0-02 后键域 = (DraftId, StageCode, OperationCode)，
                //   同一工序至多一条）描述的是**同一执行批沿工序流动的同一份物理数量**，不是多份互不重叠的
                //   独立产出。旧实现直接 `Sum` ⇒ 把同一数量按工序重复扣除：两工序各报 10、需求 20 时
                //   锁定覆盖被判为 20 ⇒ 「剩余 10」被误判为 0 ⇒ **静默漏排**。
                //   冻结身份原则：多 Operation 同一执行批不得重复扣业务量。
                //
                //   覆盖量口径（单执行批）：取该需求下各锁定工序记录的**最大覆盖量**。
                //     推导：单批数量 Q 沿工序流动时，任一工序持有的数量 ≤ Q，且整批必在某工序上被完整持有
                //     ⇒ max(各工序锁定量) = 该执行批的实际数量 Q。按条数求和 = 把 Q 重复计了工序数次。
                //
                //   并行多 Slice 的**独立性**由独立 Demand（各自 LogicalDemandKey / AllocationSequence）表达，
                //   外层逐需求循环已保证每个 Slice 各计一次；同需求内不存在「独立 Slice」这一载体。
                //
                //   ⚠ **未闭合的输入契约缺口**（如实登记，属 2号位 职责，本号位不自行造字段、不造假判据）：
                //     契约未提供**分量身份**（Slice/Batch 键）与**按工序序的产量语义**（YIELD 下各工序净产出
                //     本应逐工序不同）。当前口径仅在「同需求单批流动」前提下成立；若输入实际含同需求多批
                //     部分重叠，`Max` **低估**覆盖 ⇒ **多排**。
                //     **0号位 2026-10-09《APS_V1_4_20261009.md》§三 CONTRACT-P0 明判**：
                //       「**不能用『保守多排』定义为合法业务结果**；制造计划多排与漏排一样属于数量真相违规。」
                //     ⇒ 故此处**不得**把 `Max` 当作已达标口径 —— 本形态**未闭合**，件已出致 2号位
                //       （《APS_V1_20261009_锁定分量身份与跨Stage同名工序依赖边_1号位致2号位_技术说明》§三 G-2）。
                //     **为何不能自行落 Fail Closed**（本号位已逐路核验）：
                //       ① 两处载体（`Core/Dto/DomainSolveRequest.cs:272-294` `ExecutionConstraint` 与本文件
                //          `LockedTaskConstraint`）**均无**分量身份字段；
                //       ② 唯一候选判别器 `TaskKey` **不可用** —— 其语义是「跨轮次识别同一 Task」
                //          （`DomainSolveRequest.cs:293`），且本模型**每工序各自一个 Task** ⇒ 同一份单批锁定的
                //          `OP10`/`OP20` 两条记录 `TaskKey` **本就不同** ⇒ 相异不能推出「分量相异」（会误杀合法输入）；
                //       ③ 数量相等/相异两个方向**都不成立**（复审例子：两个独立锁定批**各 3 件**，数量相等）；
                //       ④ 「同一需求 >1 条锁定记录一律 Fail Closed」会**误杀**契约允许的
                //          「多个 Operation 指向同一份数量」合法形态。
                //     ⇒ 唯一不误判且不造假字段的处置 = 请求 2号位 消歧（件已出，等待回执）。
                var lockedNetOutputQty = demandLockedTasks.Count == 0
                    ? 0m
                    : demandLockedTasks.Max(t => t.LockedNetOutputQty ?? t.LockedQuantity ?? demand.NetOutputQty);
                var lockedPlannedProcessQty = demandLockedTasks.Count == 0
                    ? 0m
                    : demandLockedTasks.Max(t => t.LockedPlannedProcessQty ?? t.LockedQuantity ?? demand.PlannedProcessQty);

                // ── P0-03（0号位 2026-10-09《APS_V1_3_20261009.md》§三）+ NEW-P1-02（《APS_V1_4_20261009.md》§三）
                //    **锁定数量的完整输入有效性判定必须先于「完全锁定直接跳过」** ──
                //   复审判词（成立）：旧实现把校验放在 `if (lockedNetOutputQty >= demand.NetOutputQty) continue;`
                //   **之后** ⇒ 超界/负量都必先 `continue`，Fail Closed 分支**不可达**。
                //   现顺序（V1_3 §六.1「先受控 Fail Closed，再判断全量覆盖」）：
                //     ① **非负**：任一锁定记录任一锁定量为负 ⇒ 受控 Fail Closed。
                //        （V1_4 §三 NEW-P1-02 点名的漏检：`需求净产出=10 / 锁定净产出=-1` 曾被算成「剩余 11」
                //          而在本闸门放行 ⇒ 不得以 Phase5 事后检查替代输入校验。）
                //     ② **上界**：任一覆盖量**超出**其需求总量 ⇒ 受控 Fail Closed（口径不自洽）。
                //     ③ **双数量一致性**（只判「可排程性」，**不推导良率**——V1_4 §三「不能仅凭数值大小推导
                //        良率关系」）：
                //        - 净产出**仍有剩余**、加工量**已无剩余** ⇒ 剩余净产出无任何加工承载 ⇒ 计划**不可表达** ⇒ Fail Closed；
                //        - 净产出**已无剩余**、加工量**仍有剩余** ⇒ 只有一侧全量覆盖，该组合的业务语义未经
                //          2号位 书面定义 ⇒ **不擅自当作合法而跳过** ⇒ Fail Closed（待契约后按其口径放行）。
                //     ④ 仅当**两类覆盖量均全量**（各 `>=` 其需求总量）才是「完全锁定」⇒ 跳过排程。
                //   依据 V1_3 §三：「覆盖量**严格等于**已声明需求且**其它量也合法**才能跳过」。
                var negativeLockRecord = demandLockedTasks.FirstOrDefault(t =>
                    (t.LockedQuantity ?? 0m) < 0m
                    || (t.LockedNetOutputQty ?? 0m) < 0m
                    || (t.LockedPlannedProcessQty ?? 0m) < 0m);
                if (negativeLockRecord != null || lockedNetOutputQty < 0m || lockedPlannedProcessQty < 0m)
                {
                    throw new SolverInputContractException(
                        "锁定数量输入非法：锁定量为负（口径不自洽）。" +
                        $"LogicalDemandKey={demand.LogicalDemandKey}, " +
                        $"锁定量={negativeLockRecord?.LockedQuantity}, " +
                        $"锁定净产出={negativeLockRecord?.LockedNetOutputQty}, " +
                        $"锁定加工量={negativeLockRecord?.LockedPlannedProcessQty}, " +
                        $"锁定工序={negativeLockRecord?.StageCode}/{negativeLockRecord?.OperationCode}, " +
                        $"聚合净产出覆盖={lockedNetOutputQty}, 聚合加工量覆盖={lockedPlannedProcessQty}");
                }

                if (lockedNetOutputQty > demand.NetOutputQty || lockedPlannedProcessQty > demand.PlannedProcessQty)
                {
                    throw new SolverInputContractException(
                        "锁定数量闭合失败：锁定覆盖量超出需求总量（口径不自洽）。" +
                        $"LogicalDemandKey={demand.LogicalDemandKey}, " +
                        $"NetOutputQty={demand.NetOutputQty}, 锁定净产出覆盖={lockedNetOutputQty}, " +
                        $"PlannedProcessQty={demand.PlannedProcessQty}, 锁定加工量覆盖={lockedPlannedProcessQty}");
                }

                var netFullyCovered = lockedNetOutputQty >= demand.NetOutputQty;
                var procFullyCovered = lockedPlannedProcessQty >= demand.PlannedProcessQty;

                // ④ 两类覆盖量**均全量** ⇒ 完全锁定，跳过排程（不产新 Task；锚点由 Phase2 物化保留）。
                if (netFullyCovered && procFullyCovered)
                {
                    continue;
                }

                // ③ 只覆盖一侧 ⇒ 口径不自洽 / 语义未定 ⇒ 受控 Fail Closed（**不得**静默跳过或静默排剩余）。
                if (netFullyCovered != procFullyCovered)
                {
                    var which = netFullyCovered
                        ? "净产出已全量覆盖、加工量仍有剩余（该组合语义未经 2号位 契约定义）"
                        : "净产出仍有剩余、加工量已无剩余（剩余净产出无加工承载）";
                    throw new SolverInputContractException(
                        "锁定数量口径不一致：" + which + "。" +
                        $"LogicalDemandKey={demand.LogicalDemandKey}, " +
                        $"NetOutputQty={demand.NetOutputQty}, 锁定净产出覆盖={lockedNetOutputQty}, " +
                        $"PlannedProcessQty={demand.PlannedProcessQty}, 锁定加工量覆盖={lockedPlannedProcessQty}");
                }

                // 部分锁定：计算剩余数量，创建剩余需求对象
                var remainingNetOutputQty = demand.NetOutputQty - lockedNetOutputQty;
                var remainingPlannedProcessQty = demand.PlannedProcessQty - lockedPlannedProcessQty;

                // 创建剩余需求对象（只排这部分）
                // 2026-10-29：克隆体已抽成 `CloneDemandForPartialLock` 单一实现 —— 此前内联在本主循环里，
                //   漏拷只能靠人肉清点发现；实测**确实漏了** `DemandGoal` / `QuantityAuthority` 两个已存在字段
                //   （前者是冻结四层目标②「履约优先」的输入，后者是数量权威分级输入，见 2号位 2026-10-29 来件 §三）。
                //   抽出后由 `CloneDemandWithBatchQty` 同一族单测按**反射逐字段**核保真 ⇒ 以后再漏会红。
                actualDemand = CloneDemandForPartialLock(demand, remainingNetOutputQty, remainingPlannedProcessQty);
            }
            // ── P0-05（0号位 2026-10-07 (5).md）：连续份额**输入完整性 Fail Closed** ──
            //   判据必须**从 `IsContinuation` 出发**，而**不是**从「有没有 RouteCode」倒推。
            //   旧实现用 `RouteCode 非空 || PathId 非空` 决定「固定路径 / 自由候选」⇒
            //   `IsContinuation=true` 但缺 Route/Path 的 A/B 会掉进自由候选选路（把 A/B 当 C 桶），
            //   违反 v1.6「A/B 输入必须带真实固定 RouteCode / PathId / StartOperation 且不得切换 Routing」。
            //
            //   硬校验（任一缺失 ⇒ 明确 Unscheduled，**禁止**进入 Routing 竞争；
            //   指定 Route/Path 是否**真实存在于图中**由下方 `TryGetRoutingGraph` 继续 Fail Closed）。
            if (actualDemand.IsContinuation)
            {
                var missing = new List<string>(5);
                if (string.IsNullOrEmpty(actualDemand.ContinuationKey)) missing.Add("ContinuationKey");
                if (string.IsNullOrEmpty(actualDemand.RouteCode)) missing.Add("RouteCode");
                if (actualDemand.PathId is null) missing.Add("PathId");
                if (string.IsNullOrEmpty(actualDemand.StartOperationCode)) missing.Add("StartOperationCode");
                if (!actualDemand.NoSplitMerge) missing.Add("NoSplitMerge");

                if (missing.Count > 0)
                {
                    // 与 Phase2 其它 Fail Closed 点同口径（:129/:203/:314/:325/:364…）：**只记 UnscheduledDemandKeys、
                    // 不产 Task、不写 TraceNotes**（TraceNotes 会经 SolveTraceNote 落库给 2号位，不得自造码）。
                    result.UnscheduledDemandKeys.Add(actualDemand.LogicalDemandKey);
                    RecordPhase2Block(constraints, actualDemand.LogicalDemandKey,
                        Phase2BlockCodes.ContinuationInputIncomplete,
                        Phase2BlockCodes.ContinuationInputIncomplete,
                        Phase2BlockEvidence.FactInput,
                        $"Phase2 出口=P2_CONTINUATION_INPUT_INCOMPLETE：`IsContinuation=true` 但缺 "
                        + $"{string.Join("/", missing)}（A/B 连续份额输入完整性 Fail Closed）"
                        + " ⇒ 不产计划，未进入任何资源/槽位检索。");
                    continue;
                }
            }

            // ── MSDC Stage 级隔离（裁决 v1.2 §4）：必要链穿过缺/冲突 MSDC Stage 的需求 **调度前**判 U ──
            //   工序已按 Stage 级剔除（同物料独立完整链不连坐），但缺行工序的前后依赖会被
            //   GetOperationsFromStage 丢弃 ⇒ 若放行会排部分链当完整成功（裁决禁止）。故此处先闸住：
            //   记未排 + 留痕，Reason 由 Phase5 IsMissingDepartmentContext（需求级）补 MISSING_PRODUCTION_DEPARTMENT_CONTEXT。
            //   合法 LT-only 需求不在本集合（无 Routing 工序的 Stage 不进缺失判定）⇒ 不误挡纯 LT 计时。
            if (constraints.MissingDepartmentContextDemandKeys.Contains(actualDemand.LogicalDemandKey))
            {
                result.UnscheduledDemandKeys.Add(actualDemand.LogicalDemandKey);
                RecordPhase2Block(constraints, actualDemand.LogicalDemandKey,
                    Phase2BlockCodes.NoRouting,
                    Phase2BlockCodes.NoRouting,
                    Phase2BlockEvidence.FactInput,
                    $"Phase2 出口=P2_NO_ROUTING：物料 {actualDemand.MaterialId} 本需求必要链穿过缺/冲突 MSDC 的 Stage"
                    + "（MSDC Stage 级隔离，裁决 v1.2 §4）⇒ 无合法完整替代路径，局部未排；同物料独立完整合法链需求不连坐。"
                    + "不删缺行工序后当完整成功，不伪造部门，不把有限工序缺数据变成 LT。");
                continue;
            }

            // ── 需求级路径候选解析（Path-aware，0号位 2026-10-07 裁决 Q-3 / §四）──
            //
            //   ① 需求**自带固定路径**（v1.6：「A/B 输入必须带真实固定 RouteCode / PathId / StartOperation」）
            //      ⇒ 固定该条，**不选路**；图中不存在该路径 ⇒ **Fail Closed**
            //      （Q-3 红线：不得回退 TryGetSingleRoutingGraph 猜唯一 Path）。
            //   ② 无固定路径（Free Slice / C桶）
            //      ⇒ 取该物料全部候选 Path；1 条 = 既有单路径行为（零回归），N 条 = 候选内联合择优。
            //
            //   ⚠ 禁止用「候选条数」反推 A/B/C 身份（0号位 裁决 §四）—— 桶身份只认 IsContinuation / 固定路径。
            if (!constraints.TryGetRoutingGraphs(actualDemand.MaterialId, out var allPaths))
            {
                // 无工艺路线 → 无法排程
                // ── O-009（0号位 2026-11-23 §二A）：合法无 Routing **不得整条错停** ──
                //   三条同时成立才走"只计时"：①输入有该物料的 Stage 链；②链上每个 Stage 都有合法小时 LT；
                //   ③输入**不含**该物料的工序行（真·无 Routing；含行未建图属我方 BuildRoutingGraphs，仍按未排）。
                //   此时 Phase5 `StageTimingNodeBuilder.Build` 会产出 StageTimingNode（`HasRoutingInScope=false`
                //   不会抑制候选提前期），本需求**不计未排**；**不伪造 Task**，WORK 窗口不足时仍由既有 Issue 留痕。
                if (IsRoutelessTimingOnly(actualDemand, request, constraints, chainIndex))
                {
                    continue;
                }

                result.UnscheduledDemandKeys.Add(actualDemand.LogicalDemandKey);
                RecordPhase2Block(constraints, actualDemand.LogicalDemandKey,
                    Phase2BlockCodes.NoRouting,
                    Phase2BlockCodes.NoRouting,
                    Phase2BlockEvidence.FactInput,
                    $"Phase2 出口=P2_NO_ROUTING：物料 {actualDemand.MaterialId} 在本次输入里**一条 Routing 图都没有**"
                    + "（`ConstraintContext.TryGetRoutingGraphs` 未命中）⇒ 不产计划，未进入任何资源/槽位检索。"
                    // 2026-11-02（纯观测）：分清「输入里没有」与「有行但图没建出来」——前者归上游装载，
                    //   后者是我方 `BuildRoutingGraphs` 的锅。此前两种情况报文一模一样，无法归因。
                    + "［归因："
                    + (constraints.MaterialsWithRoutingInput.Contains(actualDemand.MaterialId)
                        ? "输入**含**本物料的工序行但未建出图（我方 BuildRoutingGraphs）］"
                        : "输入**不含**本物料的任何工序行（上游装载/过滤）］")
                    // ── 2026-11-21：按冻结**分因**（09 验收包 G0-C-02 / 废止清单 O-009）──
                    //   冻结口径：无 Routing Stage 不生成 Task，只形成 StageTimingNode；
                    //   「缺合法小时 LT」⇒ `STAGE_LEADTIME_MISSING`，**受影响需求局部未排、其他需求继续**。
                    //   ⚠ 只改**诊断正文**，官方 `UnscheduledTasks.Reason` 仍是既有码（值域封闭，不自造新码）。
                    + ClassifyNoRouting(actualDemand, request, constraints, chainIndex));
                continue;
            }

            List<KeyValuePair<RoutePathKey, RoutingGraph>> candidatePaths;
            if (!string.IsNullOrEmpty(actualDemand.RouteCode) || actualDemand.PathId is not null)
            {
                if (!constraints.TryGetRoutingGraph(
                        actualDemand.MaterialId, actualDemand.RouteCode, actualDemand.PathId, out var fixedGraph))
                {
                    // Fail Closed：需求声明了固定路径但图缺失 ⇒ 不排（不猜、不跨 Path 找替代节点）
                    result.UnscheduledDemandKeys.Add(actualDemand.LogicalDemandKey);
                    RecordPhase2Block(constraints, actualDemand.LogicalDemandKey,
                        Phase2BlockCodes.FixedPathMissing,
                        Phase2BlockCodes.FixedPathMissing,
                        Phase2BlockEvidence.FactInput,
                        $"Phase2 出口=P2_FIXED_PATH_MISSING：需求声明了固定路径 "
                        + $"RouteCode='{actualDemand.RouteCode}' PathId={actualDemand.PathId?.ToString() ?? "null"}，"
                        + $"但物料 {actualDemand.MaterialId} 的图里**没有这条路径**（不猜、不跨 Path 找替代节点）"
                        + "⇒ 不产计划，未进入任何资源/槽位检索。");
                    continue;
                }

                // R2-F ①（0号位 2026-10-14 第七轮 §八.2a）：需求**固定**的那条 Path 本身因模式越域被整条排除
                //   ⇒ 与「图缺失」**同出口**（未排、不产 Task、不跨 Path 找替代节点）。
                //   该候选 Path 的输入契约 Issue 已由 Phase1（`ValidateOperationPlanningModes`）逐需求登记
                //   （Error 级），本处**不**重复留痕、**不**改 Success。
                if (fixedGraph.IsOperationPlanningModeInvalid)
                {
                    result.UnscheduledDemandKeys.Add(actualDemand.LogicalDemandKey);
                    RecordPhase2Block(constraints, actualDemand.LogicalDemandKey,
                        Phase2BlockCodes.FixedPathModeInvalid,
                        Phase2BlockCodes.FixedPathModeInvalid,
                        Phase2BlockEvidence.FactInput,
                        $"Phase2 出口=P2_FIXED_PATH_MODE_INVALID：需求固定的路径 "
                        + $"RouteCode='{actualDemand.RouteCode}' PathId={actualDemand.PathId?.ToString() ?? "null"} "
                        + "因 `OperationPlanningMode` 越域被整条排除（详见 Phase1 的 Error 级输入契约 Issue）"
                        + "⇒ 不产计划，未进入任何资源/槽位检索。");
                    continue;
                }

                candidatePaths = new List<KeyValuePair<RoutePathKey, RoutingGraph>>
                {
                    new(RoutePathKey.Of(actualDemand.RouteCode, actualDemand.PathId!.Value), fixedGraph)
                };
            }
            else
            {
                // R2-F ①（0号位 2026-10-14 第七轮 §八.2a）：`OperationPlanningMode` 越域的候选 Path
                //   **整条不成立** ⇒ 从候选中**剔除**（该 Path 不得产出任何 FinalTask），
                //   其余完整合法 Path 照常参与 C 桶候选择优。剔除后候选为空 ⇒ 下方
                //   `plannedCandidates.All(...)` 对空集合为 true ⇒ 走既有未排语义（③ 类）。
                candidatePaths = allPaths.Where(kv => !kv.Value.IsOperationPlanningModeInvalid).ToList();
            }

            // 步骤 1：为每条候选求工序列表（纯读，不改任何上下文）。
            var plannedCandidates = new List<(RoutePathKey Key, RoutingGraph Graph, List<OperationNode> Ops)>();
            // 2026-11-07 v5.0 A3：候选工序序列指纹集合 —— **只用于统计重复候选条数**。
            //   判据口径 = 「本需求内工序序列逐字相同」⇒ 这是记忆化能省钱的**上界**；
            //   真实记忆化还要求占用基线/前置承接/Setup 邻居等另外几项相等，只会比这个数更小。
            //   纯观测：不影响候选顺序、不影响择优、不改任何上下文。
            var opSignatureSeen = new HashSet<string>(StringComparer.Ordinal);
            // ── 2026-12-16 D1-a 第二步：链首无 OP 段推进后的**有效起点 Stage**（逐候选 Path 一份）──
            //   未推进的候选沿用原 `StartStageCode` ⇒ 既有行为逐字不变。
            //   下游 `RunCandidate` 据此把链首 LT 推成硬下界（见 `ScheduleDemandOperationsCore`），
            //   保证「按哪个 Stage 裁的工序」与「按哪个 Stage 前置的时间」**同源**。
            var effectiveStartStageByCandidate = new Dictionary<int, string>();
            foreach (var (pathKey, graph) in candidatePaths)
            {
                var ops = GetOperationsFromStage(
                    actualDemand.StartStageCode,
                    actualDemand.StartOperationCode,
                    graph,
                    constraints,
                    out var reason,
                    actualDemand.RequiredStageCode);

                // ── 2026-12-16 D1-a 第二步（v1.9 执行函 §6 第 84 行「支持 **LT→OP**」）──────────
                //   实测 251 条裁空里 **21 条混合链**：起点 Stage 在权威链内、本身合法无工序行
                //   （BJ_EXTRU 8 / BJ_MACH 13），链序在后的 Stage 有工序行 ⇒ 曾被整条误判 P2_NO_OPERATIONS。
                //   现按冻结推进起点到**首个有 OP 的阶段**；链首无 OP 段的 LT 由第一步（r15096）
                //   在 Phase1 以 `FromStageCode=空` 登记，本步在 `ScheduleDemandOperationsCore`
                //   把它推成**硬下界**（正排/倒排/MIXED 同一收口）⇒ **不会**在 PlanningStart 即开工。
                //   ⚠ 权威层级更正：Phase1 原注释「链首…本次不扩」是 **2026-10-29 那一轮的自我限制**，
                //     v1.9 文末「本版完整替代 v1.8 实施要求」⇒ 以 v1.9 为准，此项属已分派的活儿。
                //   任一前提不成立（缺链/缺LT/WORK推不动/续排/带PI/目标Stage无工序）⇒ **保持原未排**。
                var effectiveStartStage = actualDemand.StartStageCode;
                //   ⚠ 闸**只看 `ops.Count == 0`，不看 `reason`**：起点 Stage 在图里不存在时
                //     `GetOperationsFromStage:3818` 给的是**业务失败原因**（"StartStageCode 不存在于 Routing"），
                //     而 `reason == null` 专指**图有环**（技术失败）。A1 恰恰是前者
                //     ⇒ 若把推进挂在 `reason == null` 上，本修复**永远进不去**（实测已中招并改正）。
                //     有环时 `TryResolveRoutelessHeadAdvance` 仍会放行，但随后按新起点重裁**依旧为空**
                //     ⇒ 落回下方既有 `ops.Count == 0 && reason == null` 的 P2_ROUTING_CYCLE 分支，口径不变。
                if (ops.Count == 0
                    && TryResolveRoutelessHeadAdvance(
                        actualDemand, request, constraints, chainIndex, graph, out var headToStage))
                {
                    ops = GetOperationsFromStage(
                        headToStage,
                        actualDemand.StartOperationCode,
                        graph,
                        constraints,
                        out reason,
                        actualDemand.RequiredStageCode);

                    if (ops.Count > 0)
                    {
                        effectiveStartStage = headToStage;
                    }
                }

                if (ops.Count == 0 && reason == null)
                {
                    // P0-03修复：Routing有环或非法，属于技术失败（与既有单路径语义一致）
                    //
                    // ── 2026-10-27 修复：**不得 `return result`**（整域中途放弃） ──
                    //   【实测】PV190 两次整程实跑（2026-10-27 15:27 / 15:48）**同一位置**停在
                    //     `Phase2DemandsProcessed = 4,449 / 42,501` —— 只跑了 **10.5%**，
                    //     其后 **38,052 条需求既没排、也没进 `UnscheduledDemandKeys`** ⇒ 数据整片消失，
                    //     直接违反 `U-003`（规则清单 v1.9 `:193`「按 Demand 真实闭合…**不得丢数**」）
                    //     与 `09 v2.0:67`（「数量消失…阻断主链验收」）。
                    //   【还顺带丢了两样】这个 `return` 从循环体内直接返回，跳过了循环之后的
                    //     `result.AllocationTaskShare = allocationTaskShare`（**合批血缘整片丢失**，
                    //     而 Phase5 的份额闭合/需求构成全靠它）与 `result.Phase2BlockedDetails`
                    //     （未排原因自报）。
                    //   【为什么不是「放宽技术失败」】`TechnicalFailure` 照旧置位、原因照旧给 ——
                    //     非法 Routing 输入**必须**让本 Run 失败暴露，本项一字未松。
                    //     改的只是「一条需求的图有环」的执行范围：从**整域中止**降为**只剔除这条候选 Path**，
                    //     与紧邻上方 `IsOperationPlanningModeInvalid` 的既有口径一致（剔除该 Path，
                    //     其余 Path 照常参与；全 Path 都产不出工序时由下方
                    //     `plannedCandidates.All(p => p.Ops.Count == 0)` 走**既有未排语义**）。
                    result.TechnicalFailure = true;
                    result.TechnicalFailureReason ??= $"Routing图非法或存在环：MaterialId={actualDemand.MaterialId}, Route={pathKey}";
                    RecordPhase2Block(constraints, actualDemand.LogicalDemandKey,
                        Phase2BlockCodes.RoutingCycle,
                        Phase2BlockCodes.RoutingCycle,
                        Phase2BlockEvidence.FactInput,
                        $"Phase2 出口=P2_ROUTING_CYCLE：MaterialId={actualDemand.MaterialId} RouteCode='{pathKey.RouteCode}' "
                        + $"PathId={pathKey.PathId} 的 Routing 图存在环（拓扑序未覆盖全部工序）⇒ **该候选 Path** 不产计划；"
                        + "其余候选 Path 与其余需求照常求解（2026-10-27：改前此处 `return` 会中止整个 Phase2）。");

                    // ── 2026-11-02：被剔掉的候选 Path **必须逐需求留痕**（不能只进 `ConstraintContext.Phase2BlockedDetails`）──
                    //   【缺口】`RecordPhase2Block` 只写 `ConstraintContext.Phase2BlockedDetails`，而那份登记**只有 Phase5 对
                    //     「未排需求」才读**（`PhaseFiveCompression.cs:315`）⇒ 一条需求若靠**另一条合法候选 Path
                    //     排上了**，它这条被剔的 Path 在出口上**一个字都没有**：既不产 `SolveTraceNote`，
                    //     也不产 `ExplanationFact`。N24「失败粒度」里「需求级不可规划却看不出是哪条路径」即由此而来。
                    //   【做法】在此直接追加一条 `SolveTraceNote`（既有对外载体，经 `constraints.TraceNotes`
                    //     → `DomainSolveResult.SolveTraceNotes` 导出，**不新增 Core 字段**），
                    //     **不论该需求最后排没排上都留**；`Message` 必须点名具体 Route/Path。
                    //   【码】取 Phase2 既有出口名 `P2_ROUTING_CYCLE`，**不自造新枚举** ——
                    //     `SolveTraceNote.ReasonCode` 属**决策说明层**，不进冻结 15 码（先例见 `:1160` 附近）。
                    //   【去重】同一 (需求, RouteCode, PathId) 只写一条，避免多轮尝试重复堆行。
                    var cycleTraceKey = $"{actualDemand.LogicalDemandKey}|{pathKey.RouteCode}|{pathKey.PathId}";
                    if (_routingCycleTraceKeys.TryAdd(cycleTraceKey, 0))
                    {
                        constraints.TraceNotes.Add(new SolveTraceNote
                        {
                            Key = actualDemand.LogicalDemandKey ?? string.Empty,
                            ReasonCode = "P2_ROUTING_CYCLE",
                            Message = $"候选路径被剔除：MaterialId={actualDemand.MaterialId} "
                                + $"RouteCode='{pathKey.RouteCode}' PathId={pathKey.PathId} 的 Routing 图存在环"
                                + "（拓扑序未覆盖全部工序）⇒ 该 Path 不产计划；其余候选 Path 与其余需求照常求解。",
                            Level = "Warning"
                        });
                    }

                    continue;
                }

                plannedCandidates.Add((pathKey, graph, ops));
                effectiveStartStageByCandidate[plannedCandidates.Count - 1] = effectiveStartStage;

                // 2026-11-07 v5.0 A3：登记本条候选（下标在 Add 之前 = 原下标）。
                SolverDiagnostics.CountRoutingCandidate(
                    plannedCandidates.Count - 1, ops.Count, !opSignatureSeen.Add(OpSequenceSignature(ops)));
            }

            if (plannedCandidates.All(p => p.Ops.Count == 0))
            {
                // ── 2026-12-16 D1（v1.9 §1「合法无 OP 按 Stage WORK LT」）──
                //   图是**物料级**共享的：同物料邻需求从工序段起排就会把图建出来，
                //   于是本需求走不到 `:1427` 的无图分支，起点段合法无 OP 却被判 P2_NO_OPERATIONS。
                //   此处补一次**在范围链内纯 LT 尾段**判定：成立则与无图分支同处理（`continue`，
                //   不计未排、不造 Task，由 Phase5 `StageTimingNodeBuilder` 产 StageTiming 段）。
                //   ⚠ 只放行「在范围链内一段工序都没有」；混合链（链序在后有 OP）仍返回 false，
                //     行为逐字不变（那类须先扩 R09-③ 到链首，已列请示）。
                var opStagesInGraphs = new HashSet<string>(
                    plannedCandidates.SelectMany(p => p.Graph.Operations.Keys.Select(k => k.StageCode)),
                    StringComparer.Ordinal);
                if (IsInScopePureLeadTimeTail(
                        actualDemand, request, constraints, chainIndex, opStagesInGraphs))
                {
                    continue;
                }

                // S26：全部候选的 StartStage/StartOperation 均非法 ⇒ 业务 Unscheduled（非技术失败，不静默回退）
                result.UnscheduledDemandKeys.Add(actualDemand.LogicalDemandKey);
                RecordPhase2Block(constraints, actualDemand.LogicalDemandKey,
                    Phase2BlockCodes.NoOperations,
                    Phase2BlockCodes.NoOperations,
                    Phase2BlockEvidence.FactInput,
                    $"Phase2 出口=P2_NO_OPERATIONS：物料 {actualDemand.MaterialId} 的 "
                    + $"{plannedCandidates.Count} 条候选路径**全部**裁出空工序列表"
                    + $"（StartStageCode='{actualDemand.StartStageCode}' "
                    + $"StartOperationCode='{actualDemand.StartOperationCode}'）"
                    + "⇒ 工序循环一次都没进，未进入任何资源/槽位检索。");
                continue;
            }

            // 块3/块4（任务喂任务，方案A）：子件完成时间 → 父件动态物料下界。
            // 拓扑序保证排父件时子件已排过；子件未成功排程则父件缺料 → Unscheduled。
            var missingChildren = new List<string>();
            var missingByQuantity = new List<string>();
            // ── 2026-12-04（Q11）：数量闸预留**先记在需求本地**，排程失败才丢弃 ──
            //   旧实现直接写全局 `childConsumedByParents`，父件随后「资源/路径排不下」时预留**不回滚**
            //   ⇒ 同一子件的可信量被本次失败永久吃掉，后续合法父件被误判缺料。
            //   现：本地副本从全局起算 → 本需求成功（或部分落定）才合并回全局；**零落定即丢弃**。
            Dictionary<string, decimal>? quantityReservations = null;
            if (constraints.EnforceCrossMaterialQuantityGate)
            {
                quantityReservations = new Dictionary<string, decimal>(StringComparer.Ordinal);
                if (constraints.CrossMaterialParentToChildren.TryGetValue(demand.LogicalDemandKey, out var gateChildren))
                {
                    foreach (var gateChildKey in gateChildren)
                    {
                        if (childConsumedByParents.TryGetValue(gateChildKey, out var alreadyUsed))
                        {
                            quantityReservations[gateChildKey] = alreadyUsed;
                        }
                    }
                }
            }

            var dynamicMaterialFloor = GetDynamicMaterialFloor(
                demand.LogicalDemandKey, constraints, demandCompletion, out bool childUnavailable, missingChildren,
                leadTimeOnlyCompletion, demandLandedNet: demandLandedNet, missingByQuantity: missingByQuantity,
                parentNetOutputQty: demand.NetOutputQty,
                childConsumedByParents: quantityReservations);

            var sharedSupplyReservations = new Dictionary<string, decimal>(StringComparer.Ordinal);
            // 0号位 v2.23 §2.1：检查时选中的逐来源份额（提交点照此提交，不再 FIFO 重推）。
            var sharedSupplyReservationDetails = new Dictionary<(string ChildKey, string SourceId), decimal>();

            // 2026-11-30 诊断探针（APS_CHAIN_TRACE_DEMANDS 白名单；未设环境变量 ⇒ 恒 false，零开销）：
            //   跨物料下界「算出来」这一刻的值 + 子件表规模 + 是否判缺料 —— 用于定位 DEPORD
            //   （下游开工早于上游完工）是「下界算出即错」还是「下界对了但排程没采用」。
            if (ChainTrace.IsTarget(demand.LogicalDemandKey))
            {
                constraints.CrossMaterialParentToChildren.TryGetValue(demand.LogicalDemandKey, out var traceChildren);
                ChainTrace.Write(demand.LogicalDemandKey, null, "P2", "-", demand.StartStageCode,
                    "FLOOR", a: $"children={traceChildren?.Count ?? 0}",
                    b: ChainTrace.T(dynamicMaterialFloor),
                    note: $"childUnavailable={childUnavailable};leadTimeOnlyCount={leadTimeOnlyCompletion?.Count ?? 0};reqAvailable={ChainTrace.T(demand.RequiredAvailableTime)}");
            }

            if (childUnavailable)
            {
                // ── 归因观测（见循环上方 2026-11-02 注释）：只改报文文案，**不动任何判定** ──
                while (unschedAbsorbed < result.UnscheduledDemandKeys.Count)
                {
                    unschedSoFar.Add(result.UnscheduledDemandKeys[unschedAbsorbed]);
                    unschedAbsorbed++;
                }

                int childFailed = 0, childNotYet = 0, childDangling = 0, childReleased = 0;
                var notYetSample = new List<string>(2);
                var danglingSample = new List<string>(2);
                var releasedSample = new List<string>(2);
                // 2026-11-04（纯观测）：把「已失败」的子件**按它自己的出口成因分档** —— 此前只知数量、
                //   不知成因，导致 5,514 片连坐里除缺部门外那三千多条查不出来源。
                var failedByCause = new Dictionary<string, int>(StringComparer.Ordinal);
                // ── 2026-11-25（0号位 v1.3 §2.2 级联追源所需）：**逐子件明细** ──
                //   原先只给各类计数 + 2 个样本 ⇒ 无法从结果侧还原「父件到底在等哪个子件、为什么」，
                //   级联只能靠 `ledger.parentDemandKeys` 反推，而该载体与 Phase2 实际使用的父子关系**不一致**
                //   （实测 `999634_162080`：Phase2 说 2 个子件、links 有 31 条、parentDemandKeys 亦不符）。
                //   ⇒ 此处把**每个缺失子件的键与其归类**逐条写进报文，使追源可直接从结果完成。
                var childCauseList = new List<string>(Math.Min(missingChildren.Count, 24));
                foreach (var childKey in missingChildren)
                {
                    if (unschedSoFar.Contains(childKey))
                    {
                        childFailed++;

                        // ⚠ 顺序必须与 Phase5 的**判定优先级**一致：缺部门 > StageSeq > 日历 > Phase2 出口码。
                        //   原因：缺部门的需求被 Phase1 剔除全部工序行 ⇒ Phase2 看到「零工序」⇒
                        //   其 `ConstraintContext.Phase2BlockedDetails` 留下的是 `P2_NO_ROUTING`；若先读它，
                        //   缺部门会被误记成无工艺（2026-11-04 第十七轮首版即犯此错）。
                        var cause = "(其它)";
                        var childDemand = demandByKey.GetValueOrDefault(childKey!);
                        if (childDemand is not null
                            && constraints.MissingDepartmentContextDemandKeys.Contains(childKey!))
                        {
                            cause = "缺部门";
                        }
                        else if (constraints.Phase2BlockedDetails.TryGetValue(childKey!, out var childDetail)
                                 && !string.IsNullOrEmpty(childDetail))
                        {
                            var m = System.Text.RegularExpressions.Regex.Match(childDetail, @"P2_[A-Z_]+");
                            cause = m.Success ? m.Value : "(Phase2他因)";
                        }

                        failedByCause[cause] = failedByCause.GetValueOrDefault(cause) + 1;
                        if (childCauseList.Count < 24)
                        {
                            childCauseList.Add($"{childKey}=已失败/{cause}/完成表={(demandCompletion.ContainsKey(childKey) ? "有" : "无")}");
                        }
                    }
                    else if (demandByKey.ContainsKey(childKey))
                    {
                        // 2026-11-24 CF-T：**已处理但既不产 Task、也不登记未排** ⇒ 是 O-009「仅计时放行」，
                        //   不是「未轮到」。真·未轮到只可能是拓扑序失效（本处保持原样，便于发现回归）。
                        if (processedDemandKeys.Contains(childKey))
                        {
                            childReleased++;
                            if (releasedSample.Count < 2) releasedSample.Add(childKey);
                            if (childCauseList.Count < 24) childCauseList.Add($"{childKey}=已放行无Task/完成表={(demandCompletion.ContainsKey(childKey) ? "有" : "无")}");
                        }
                        else
                        {
                            childNotYet++;
                            if (notYetSample.Count < 2) notYetSample.Add(childKey);
                            if (childCauseList.Count < 24) childCauseList.Add($"{childKey}=未轮到/完成表={(demandCompletion.ContainsKey(childKey) ? "有" : "无")}");
                        }
                    }
                    else
                    {
                        childDangling++;
                        if (danglingSample.Count < 2) danglingSample.Add(childKey);
                        if (childCauseList.Count < 24) childCauseList.Add($"{childKey}=悬空键");
                    }
                }

                result.UnscheduledDemandKeys.Add(demand.LogicalDemandKey);
                RecordPhase2Block(constraints, demand.LogicalDemandKey,
                    Phase2BlockCodes.ChildUnavailable,
                    Phase2BlockCodes.ChildUnavailable,
                    Phase2BlockEvidence.FactInput,
                    cascadeSourceDemandKey: missingChildren.Count > 0 ? missingChildren[0] : null,
                    text:
                    $"Phase2 出口=P2_CHILD_UNAVAILABLE：跨物料子件未排成功 ⇒ 父件拿不到动态物料下界"
                    + $"（物料 {demand.MaterialId}）⇒ 不产计划，未进入任何资源/槽位检索。"
                    + $"［评估序 {(processedDemandKeys.Count)}；缺子件 {missingChildren.Count}"
                    + $"/{(constraints.CrossMaterialParentToChildren.TryGetValue(demand.LogicalDemandKey, out var allKids) ? allKids.Count : missingChildren.Count)}："
                    + $"已失败 {childFailed}｜未轮到 {childNotYet}"
                    + $"{(notYetSample.Count > 0 ? "（例 " + string.Join(",", notYetSample) + "）" : string.Empty)}"
                    + $"｜已放行无Task {childReleased}"
                    + $"{(releasedSample.Count > 0 ? "（例 " + string.Join(",", releasedSample) + "）" : string.Empty)}"
                    + $"｜悬空键 {childDangling}"
                    + $"{(danglingSample.Count > 0 ? "（例 " + string.Join(",", danglingSample) + "）" : string.Empty)}"
                    + (missingByQuantity.Count > 0
                        ? $"｜**量不足 {missingByQuantity.Count}**（例 " + string.Join(",", missingByQuantity.Take(3)) + "）"
                        : string.Empty)
                    // 2026-11-04（纯观测）：已失败子件按**自身成因**再分档，供定位连坐链源头
                    + (failedByCause.Count > 0
                        ? "｜已失败成因：" + string.Join("、", failedByCause
                            .OrderByDescending(kv => kv.Value)
                            .Select(kv => $"{kv.Key}={kv.Value}"))
                        : string.Empty)
                    // 逐子件明细（v1.3 §2.2 级联追源）：`子件键=归类` 逗号分隔；超 24 条截断并标注总数
                    + (childCauseList.Count > 0
                        ? "｜逐子件：" + string.Join(",", childCauseList)
                          + (missingChildren.Count > childCauseList.Count
                              ? $",…(共 {missingChildren.Count} 个缺失子件，已列前 {childCauseList.Count})"
                              : string.Empty)
                        : string.Empty)
                    + "］");
                continue;
            }

            // ── 0号位 v2.16 §3：共享供给逐父顺序台账（P2 与 P4 同语义）──
            //   放在 `childUnavailable` 判定之后：子件未就绪时本需求本就走缺料出口，
            //   不在这里刷“台账未达成”的噪声（P4 还会给它一次机会）。
            var sharedSupplyUnreachedDeferred = false;
            var sharedSupplyFloorStatus = TryApplySharedSupplyFloor(
                request, result.ScheduledTasks, demand.LogicalDemandKey, constraints,
                sharedSupplyReservations, sharedSupplyFallbackReported, ref dynamicMaterialFloor,
                out sharedSupplyReservationDetails);

            // 0号位 v2.19 §2.2/§2.3：按业务顺序累计必要量超过可证明共享供给 ⇒ **局部未闭合**，
            //   不得再回落到「全量子件完工」把本父件排下（那等于把不足当充足）。
            // ── 0号位 v2.21 §3.1-3：**不在需求级一刀切** ──
            //   批策略允许拆批（`AllowSplit`）时，需求级只记「暂不判」标记，交给批循环**逐批**判断：
            //   前几批用掉合法份额、超出部分由后续批自己失败（合法部分保留 + U=真实未排）。
            //   不允许拆批（单批必须整量）时仍在此阻断，出口码不变 —— 这时「整批 40 拿不到 40」是真阻断。
            if (sharedSupplyFloorStatus == SharedSupplyFloorStatus.SupplyUnreached)
            {
                sharedSupplyUnreachedDeferred = true;
                constraints.TraceNotes.Add(new SolveTraceNote
                {
                    Key = demand.LogicalDemandKey,
                    ReasonCode = Phase2BlockCodes.SharedSupplyUnreached,
                    Level = "Info",
                    Message = "Phase2：按业务顺序累计必要量超过可证明共享供给总量；批策略允许拆批 ⇒ "
                              + "推迟到批循环逐批判断（合法部分保留、超出批各自失败），不在此整需求阻断。"
                });
            }

            // P0-08：同 PI 自由份额不得排到连续份额之前（也不得与其时间重叠）。
            // 自由份额的最早开始下界 = max(跨物料子件下界, 同 PI 连续份额完成时间)。
            if (!actualDemand.IsContinuation && !string.IsNullOrEmpty(actualDemand.ProductionInstructionNo)
                && continuityCompletionByPI.TryGetValue(actualDemand.ProductionInstructionNo!, out var continuityEnd)
                && continuityEnd > dynamicMaterialFloor)
            {
                dynamicMaterialFloor = continuityEnd;
            }

            // 调试 trace（未设 APS_PHASE5_FLOOR_TRACE 时零开销）
            TraceCrossMaterialFloor(
                "P2_FLOOR", demand.LogicalDemandKey, dynamicMaterialFloor,
                $"childUnavailable={childUnavailable};planningStart={request.PlanningStart:yyyy-MM-dd HH:mm:ss}");

            // 2026-11-16（FAMILY_CYL 整域归零真因）：把本需求的跨物料下界终值落进 constraints，
            //   供后续 Stage 合批重排读回 —— 锚点子件完工更晚时，合批不得把锚点首道拉到其子件完工之前。
            constraints.DemandMaterialFloor[demand.LogicalDemandKey] = dynamicMaterialFloor;

            // ── 0号位 v2.23 §5：在本方计算入口消费 A/B 估时 ──
            //   只做「剩余 OP 数量 × 工时秒 → 分钟数」的一次换算，并按合法 Route/Path/Slice 判身份；
            //   **不产生任何时间点**（起点未知 ⇒ 只有时长，没有日期），
            //   也不参与任何排程判定 —— 结果只进内部可追溯表，供诊断与后续 A4 联签使用。
            if (request.ProcessEstimates is { Count: > 0 })
            {
                var estimate = ProcessEstimateResolver.BuildForDemand(request, demand.LogicalDemandKey);
                if (estimate.HasDuration || estimate.HasAmbiguousIdentity || estimate.Issues.Count > 0)
                {
                    constraints.DemandProcessEstimates[demand.LogicalDemandKey] = estimate;
                }
            }

            // ── P0-01 / P0-02 / P0-03（0号位 2026-10-07《未命名的Markdown文件 (5).md》）──
            //   执行批**先于 Routing 选择**形成，判词根因是旧实现把 `LogicalDemand` **当成了** Execution Batch
            //   （批身份由 Route/Path 反推 —— 同一 Demand 拆出的两批会撞成同一个键）。
            //
            //   0号位 指定链：
            //     `Free Slice → Batch Policy → 1..N ExecutionBatchDraft(BatchDraftKey, Qty)
            //      → 每个 Batch 分别进行 Direction + RoutingCandidate + Resource + Calendar + Setup 联合求解
            //      → 每个 Batch 选择一条完整 Path
            //      → 同 Batch 全部 Operation FinalTask 共享 BatchDraftKey → 不同 Batch 必定不同 Key`
            // P0-01：按 `(MaterialId, StartStageCode→Dept)` **键控**解析本需求的 ⑧块 Batch Policy。
            // ── B-013 / 06 v1.36 §1（`:17`）/ §281：**显式消费逻辑状态**（旧「无差别返回 null」形态已判违规）──
            //   · `Valid`   ⇒ 用命中策略（正常路径）；
            //   · `Missing` ⇒ `Policy = null` ⇒ `DecideExecutionBatchPlan` 判 `BATCH_POLICY_MISSING`
            //                 ⇒ 经 `FormExecutionBatches` 走 B-010 `Q_C` 经济软 Preferred 兜底（06 §281 允许）。
            //                 ⚠ **仅当状态「可信」时**（0号位 2026-10-13 §3.3 逐字「MISSING（**可信的**业务键核对结果）」）。
            //                 ✅ **2026-10-13 起已可达**：2号位 已落载体 `SolverStrategySnapshot.BatchPolicyStates`
            //                    （《…三态载体最小形态已落码_2号位致1号位_v1.1_20261013》§二），**可信缺配由 2号位
            //                    逐键核对后下发** ⇒ 本分支由「今日不可达」转为**可达且有据**。**载体为 `null`
            //                    （旧载荷／测试夹具）时仍不可达** —— 那条路径一切非命中键判 `Unknown`。
            //   · `Invalid` ⇒ 06 §281 逐字「**不得假装 MISSING 兜底，应暴露 Issue 等待治理**」⇒ 本条需求
            //                 **Fail Closed**，且**根本不调用** `FormExecutionBatches`（⇒ 不可能误入 B-010 兜底）；
            //   · `Unknown` ⇒ 0号位 2026-10-13《未命名的Markdown文件4.md》§3.3 逐字：状态不可获得「按现有运行错误/
            //                 **输入契约缺陷**处理，**不能直接当 MISSING**；**不得静默失去净需求**」⇒ **同款 Fail Closed**
            //                 （不启 `Q_C`），但**原因类别 = 输入契约缺陷**，与业务治理 Issue 分列。
            //                 **2026-10-13 起 `Unknown` 的两个来源**：① 载体 `Unavailable`（技术失败，2号位 下发）；
            //                 ② **载体缺陷**（键未被覆盖／状态值越域／`Valid` 取不到参数行 ⇒ 我方 C-2／C-3 刻意 Fail Closed）。
            //   ⚠ **2026-10-13 行为变化（0号位 明令「必须纠正过渡期行为」）**：**载体为 `null`** 时一切非命中键
            //     均判 `Unknown` ⇒ **不取 `Q_C` 兜底**，改为 Fail Closed ＋ 未排净量追溯（「不得**静默**失去净需求」）。
            //     **载体非 `null`（生产路径）** 时按载体逐键状态判定 —— 真缺配走 `Missing`（**取 `Q_C`**），
            //     失效/无效走 `Invalid`、技术失败走 `Unknown`（均 Fail Closed）。
            var policyResolution = ResolveExecutionBatchPolicy(actualDemand, request, constraints);
            if (policyResolution.State is BatchPolicyMatchState.Invalid or BatchPolicyMatchState.Unknown)
            {
                var isInvalid = policyResolution.State == BatchPolicyMatchState.Invalid;
                if (isInvalid)
                {
                    SolverDiagnostics.CountBatchPolicyInvalid();
                    // 出口码仍取**冻结封闭集**内的 `BATCH_POLICY_CONFLICT`（ReasonCode 值域不新增第 16 码）；
                    //   「已有配置但无效」的区分信息走**原因文本** —— 与 `:618` 附近
                    //   `B010_PI_QUANTITY_CONTRACT_PENDING` 同款先例（码不变、文本区分）。
                    result.BatchPolicyHardFailures[demand.LogicalDemandKey] = "BATCH_POLICY_CONFLICT";
                    result.BatchPolicyConflicts.Add(
                        $"[{demand.LogicalDemandKey}] BATCH_POLICY_INVALID：本键存在 Batch Policy 记录但**不满足"
                        + "发布/有效化资格**（冲突/不合法/失效且未治理隔离）⇒ 按 06 §281 **不得冒充 MISSING 兜底**，"
                        + $"暴露 Issue 等待治理；匹配来源={policyResolution.MatchSource}");
                }
                else
                {
                    SolverDiagnostics.CountBatchPolicyUnknown();
                    // 出口码 = **Solver 原始诊断域**的非标值（0号位 2026-10-13 §六 逐字：Solver 原始
                    //   `UnscheduledTaskResult.Reason` 与正式 15 码**是异域**；非标值走 `ScheduleReasonCodeDomain`
                    //   的「非标值单列」通道 ⇒ 正式列写空串 + `EvidenceJson` 留原值，**不新增第 16 码**）。
                    result.BatchPolicyHardFailures[demand.LogicalDemandKey] = "BATCH_POLICY_STATE_UNAVAILABLE";
                    result.BatchPolicyUnavailableDemandKeys.Add(
                        $"[{demand.LogicalDemandKey}] BATCH_POLICY_STATE_UNAVAILABLE：Batch Policy **状态不可获得**"
                        + "（输入契约缺陷：载荷无状态位，无法区分「确无规则」与「有规则但被上游过滤」）⇒ 依 0号位"
                        + " 2026-10-13 §3.3 **不得直接当 MISSING**（**不启 `Q_C`**）、**不得静默失去净需求**"
                        + $"（本条已记未排、净需求保留追溯）；匹配来源={policyResolution.MatchSource}");
                }

                result.UnscheduledDemandKeys.Add(demand.LogicalDemandKey);
                // ⚠ 此处**不登记** `Phase2BlockedDetails`：上面 `BatchPolicyHardFailures` 已写
                //   `BATCH_POLICY_STATE_UNAVAILABLE` ⇒ Phase5 从硬失败表直接取到具体码，不走泛化 `else`
                //   ⇒ 登记的正文永远读不到（死文本）。
                continue;
            }
            var batchPolicy = policyResolution.Policy;

            // AUD-1-006 / AUD-1-D04：曾因装载未投影而传 `piFacts: null`（**2026-10-12 已通电**，见下方调用点）。
            //   ⚠ 2026-10-12 状态更新：**载体已到** —— `DomainSolveRequest.PiRemainingFacts`
            //     （`Core/Dto/DomainSolveRequest.cs:45`）与 `PiStageQuantityBaselines`（`:69`）已由 2号位
            //     于 **r13633** 投影；`PiStageQuantityBaseline` 与本地 `PiStageQuantityContext` **逐字段 1:1**
            //     ⇒ 接线本身**不需要再改 1号位 结构**，换参即可激活 B-009/B-010 门禁与 NEW-04 累计账。
            //   ✅ 2026-10-12 补（**接线就绪**，消除「那天还得改代码」的被动 —— 用户指出）：接线所需的**投影段已先落
            //     并已单测** —— `BuildPiStageQuantityIndex` / `ResolvePiStageContext`（定义见 `PiStageQuantityContext`
            //     记录之后；单测 `LPS.APS.Tests/Unit/PiStageQuantityIndexTests.cs`）。
            //     ⇒ **激活 = 本行加两个实参**（索引在建库外一次性建，勿放进逐需求循环）—— **2026-10-12 已落地**：
            //         `var piStageIndex = BuildPiStageQuantityIndex(request.PiStageQuantityBaselines, out _);`
            //         `var formation = FormExecutionBatches(actualDemand, batchPolicy,`
            //             `piFacts: request.PiRemainingFacts,`
            //             `piStageContext: ResolvePiStageContext(piStageIndex, actualDemand.ProductionInstructionNo,`
            //                 `actualDemand.MaterialId, actualDemand.StartStageCode),`
            //             `piStageLedger: piStageLedger);`
            //   ⛔ **本处「故意不接线」的原始理由（2026-10-12 上午）**：接线 = **通电**（`ApplyPiLegalQuantityGate`
            //     在 `piFacts is not null` 时即强制），而 2号位 全量 PV2 实测（2026-10-12 复测值）：
            //       · `PiRemainingFacts` 缺行 12,649 条（订单行派生、被 B-01 身份闸门挡下，本就不产行）；
            //       · 候选键收紧后 9,324 条，其中「**该 Stage 位置量 = 0**」9,309 条（**99.8%**）；
            //       · 来源不唯一 0 条（这半边干净）。
            //     ⇒ 当时通电 = 该 Domain 的 C 桶需求 **~100% 判 `PI_LEGAL_QTY_CONTRACT_PENDING` ⇒ 不成批 ⇒ 空排程**
            //       （§3.2 修过的「静默空排程」形态的近亲）。
            //   ⚠ **根因不在 2号位 装载侧**（2号位 2026-10-12《回复1012落实回复》§4.2/§六 实证）：
            //     5号位 计算器产 `FIRST_STAGE_PENDING` 的**当时唯一条件**是「存在 MES `StageProgress` 行、且首 Stage
            //     `GoodCompletedQty ≤ 0`」⇒ **PI 完全无 MES 证据时走不到这条分支**，`EnsureTotalClosure` 把整笔
            //     剩余归 **`UNLOCATED`**（而不是归入真实首 Stage 待生产位置）；实测 `UNLOCATED = 9,324 片 /
            //     805,653`、**`FIRST_STAGE_PENDING = 0 片`** ⇒ 真实首 Stage 自由量产不出量 ⇒ 不产 baseline 行。
            //     **整改方 = 5号位（`LPS.APS.BusinessRules`，非我方辖区）。**
            //   ✅ **2026-10-12 已整改（r13641，5号位）**：`ProductionInstructionPositionCalculator.cs` 两处改动 ——
            //     ① 新增「第四步半 可信首Stage待生产位置兜底」：无 Stage/XC/在途/PI库存位置、无 `IN_PROGRESS` 工单、
            //        `OperationProgress` 全 ≤ 0、`ErpRemainingQty > 0` ⇒ 按 `StagePath` 首 Stage 产
            //        `FIRST_STAGE_PENDING`（`SourceKey = "FIRST_STAGE_FALLBACK"`、`IsStrongEvidence = false`）；
            //     ② 合并步骤**透传** `FIRST_STAGE_PENDING`（此前被丢弃 —— 与 ① 独立的第二处缺陷）。
            //     单测 `U17_NoMesFactsWithStagePath_FirstStagePendingNotUnlocated` 断言「无 MES 事实 ⇒ 首 Stage 兜底、
            //     非 UNLOCATED」，并断言 `NextOperationContexts` **同步产出**（起点=首 Stage、`SliceQty`=全量）——
            //     后者是必需的：2号位 `BuildPiStageQuantityBaselines` 取 `stageFree = min(位置量, 起点量)`，**两侧都要有**。
            //   ⇒ **状态（2026-10-12 收口）：代码侧阻塞已解除 + 实测已到场 ⇒ 本处已通电（见下方调用）。**
            //     2号位《APS_V1_20261012_门禁通电信号_2号位致1号位_v1.0》§一 / §二之二 全量 PV2 复测 ——
            //     **实调我方 `BuildPiStageQuantityIndex` / `ResolvePiStageContext` / `EvaluatePiLegalQuantityGate`
            //     三件套**（经 `InternalsVisibleTo("LPS.APS.Tests")`，非复写一份规则）：候选键 9,324 ⇒
            //     **放行 9,091（97.5%）** / 拦截 233（缺 Stage 自由量 218 + 超合法量 15）；撞键 0、来源不唯一 0
            //     ⇒ 1号位 原设的「覆盖率达标」触发条件成立。**故本处接线。**
            //     通电时点口径见 1号位 致 2号位 答复件
            //     （`项目文档/1号位的意见/APS_V1_20261012_技术事项汇总回执答复_1号位致2号位_v1.0_20261012.md` §一）。
            // V1_4 NEW-04：传入**本 Run 唯一**累计账 ⇒ B-009 的 Stage 余额按 Run 累计消费。
            //   ✅ **2026-10-12 通电**（两个实参已接线）：① `piFacts` 原样透传 `request.PiRemainingFacts`；
            //     ② `piStageContext` 由上方**建库外一次性**建好的 `piStageIndex` 按需求三元组解析。
            //   ⚠ **生效面**（2号位 同件 §三 提问、与我方代码判读一致）：这一个开关**同时**激活
            //     「B-009 门禁」（有策略路径）与「B-010 缺策略保守兜底」（无策略路径）—— 二者共用同一门禁
            //     `EvaluatePiLegalQuantityGate`（`:3635` 逐字「B-009 与 B-010 共用同一门禁」；行号随编辑漂移，以函数名 `TryFormConservativePiBatch` 上方注释为准），
            //     是 0号位 判词（AUD-1-006 / V1_3 F-03）的设计口径，**非副作用**。
            //   ⚠ **回退** = 删掉这两个实参（单点、可逆）。
            var ledgerMark = piStageLedger.Mark();
            var piStageContext = ResolvePiStageContext(
                piStageIndex,
                actualDemand.ProductionInstructionNo,
                actualDemand.MaterialId,
                actualDemand.StartStageCode);

            // ══════════════════════════════════════════════════════════════════════════════
            // 0号位 v1.7 Q4 / N-05 / N-06（2026-11-19）：**PI/Stage 硬上限 = 合法部分排**，
            //   **不再**因「圆整/需求超过法定可新成批量」整条判技术冲突。
            //   逐字口径：「不得突破 PI/Stage 法定上限。可缩减到本次合法的整数可排量，必要时整条不排；
            //   只形成正常业务未排和原因，不进入技术错误」「合法物理整数上限可保守取 floor(本次真实剩余硬上限)」
            //   「取 14、原始需求剩余 0.754 作为明确未排」「若合法上限 0 ⇒ 排 0、整条未排 14.754」。
            //   实现：上限判定**复用同一门禁** `EvaluatePiLegalQuantityGate`（不复制上限公式）——
            //     先以整数目标 `Q_target`（第一类 = Q_raw；第二类 = ceil(Q_raw)）判一次；
            //     仅当原因是 `PI_LEGAL_QTY_OVER_LIMIT`（**合同前置全部成立、纯粹量超**）才截断；
            //     `PI_LEGAL_QTY_CONTRACT_PENDING`（PI 行缺失/不唯一/Stage 位置不可信）仍走原 Fail Closed 分支
            //     —— 那是**输入契约缺陷**，不得伪装成「正常容量不足」静默吞掉（v1.7 Q4 末段）。
            //   截断只改「本次排产量」，**不改原需求净量**：剩余量由 Phase5 出口记 `UnscheduledQty`
            //     （`PI_LEGAL_QTY_OVER_LIMIT`，正常业务未排，非 ERROR）。
            // ══════════════════════════════════════════════════════════════════════════════
            if (!actualDemand.IsContinuation && !actualDemand.NoSplitMerge)
            {
                var piTargetQty = actualDemand.NetOutputQty == decimal.Truncate(actualDemand.NetOutputQty)
                    ? actualDemand.NetOutputQty
                    : decimal.Ceiling(actualDemand.NetOutputQty);
                // ⚠ 必须把**本 Run 已占用**并入 Stage 上下文（V1_4 NEW-04 同一口子）：
                //   同一 PI × 同 Stage 的后续需求，可用量 = 基线 − 前面各需求已形成的批。
                //   否则第 2 条需求会按「未扣减」的基线算出一个偏大的上限 ⇒ 批级门禁照样拒，
                //   又退回「整条未排」，与 N-05 的部分排目标相悖。
                var piStageContextForCap = MergeLedgerIntoStageContext(
                    piStageContext,
                    piStageLedger,
                    actualDemand.ProductionInstructionNo,
                    actualDemand.MaterialId,
                    actualDemand.StartStageCode);
                var piCap = ResolvePiLegalIntegerCapOrNull(
                    piTargetQty,
                    actualDemand.ProductionInstructionNo,
                    actualDemand.MaterialId,
                    actualDemand.FactoryId,
                    actualDemand.StartStageCode,
                    request.PiRemainingFacts,
                    piStageContextForCap);

                if (piCap.HasValue && piCap.Value < piTargetQty)
                {
                    // 观测口径（与 `ApplyPiLegalQuantityGate` 同源）：门禁**确实判了越限并生效**——
                    //   区别只是本次按合法量部分排，而不是整条拒绝。计数器语义保持「门禁拦截次数」。
                    SolverDiagnostics.CountPiLegalQuantityGateBlocked();
                    var demandKey = demand.LogicalDemandKey;
                    var unscheduledRaw = actualDemand.NetOutputQty - piCap.Value;
                    if (unscheduledRaw < 0m) unscheduledRaw = 0m;
                    var capDetail =
                        $"PI_LEGAL_QTY_OVER_LIMIT：本次执行目标 {piTargetQty} 超出合法可用量 {piCap.Value}"
                        + $"（= min(PI Original / PI Remaining / Stage 合法自由 − 同PI同Stage已占)，"
                        + $"PI={actualDemand.ProductionInstructionNo} × 物料 {actualDemand.MaterialId}"
                        + $" × Stage {actualDemand.StartStageCode}）"
                        // 2026-11-26（M04 证据未足）：把三项**逐项**写出来并点名最紧项 ——
                        //   旧报文只给 min 结果，无法区分「PI 真没量」与「Stage 自由量被他处占用」。
                        + (DescribePiLegalCapComponents(
                               actualDemand.ProductionInstructionNo,
                               actualDemand.MaterialId,
                               actualDemand.FactoryId,
                               request.PiRemainingFacts,
                               piStageContextForCap) is string capParts
                            ? "；" + capParts
                            : "；三项分解取不到（PI 权威行 0 行或多行 / 无 Stage 上下文）")
                        + $" ⇒ 按合法整数可排量 {piCap.Value} 排产，原始需求剩余 {unscheduledRaw} 记**正常业务未排**"
                        + "（非技术 ERROR、不伪造虚拟 Task、不得突破法定上限）";

                    if (piCap.Value <= 0m)
                    {
                        // N-06：合法上限 0 ⇒ 整条未排，不产任何 Task（Phase4 也不得绕过上限去修）。
                        result.UnscheduledDemandKeys.Add(demandKey);
                        result.PiLegalQuantityBlocked[demandKey] = capDetail;
                        continue;
                    }

                    // N-05：按合法量排产。原始净量保持不动，只把**本次执行量**降到合法整数上限；
                    //   投入侧按同一比例缩放（良率口径允许小数，不整字段 Round）。
                    var scaledProc = actualDemand.NetOutputQty > 0m
                        ? actualDemand.PlannedProcessQty * piCap.Value / actualDemand.NetOutputQty
                        : actualDemand.PlannedProcessQty;
                    actualDemand = CloneDemandWithBatchQty(actualDemand, piCap.Value, scaledProc);
                    result.PiLegalQuantityCapped[demandKey] = capDetail;
                }
            }

            var formation = FormExecutionBatches(
                actualDemand, batchPolicy,
                piFacts: request.PiRemainingFacts,
                piStageContext: piStageContext,
                piStageLedger: piStageLedger);

            // P0-02：**无合法批方案**（Min/Max/AllowSplit 冲突）⇒ 本需求 fail-closed（不排），与既有
            //   Fail Closed 点同口径（`UnscheduledDemandKeys` + 不产 Task）；**绝不产出非法批**。
            //   冲突原因单独登记，供诊断/出口（出口 ReasonCode 口径另件确认）。
            if (!formation.IsLegal)
            {
                result.UnscheduledDemandKeys.Add(demand.LogicalDemandKey);

                // ── P0-01 / P0-02（0号位 2026-10-08《未命名的Markdown文件 (1)(1).md》§四 / §五）──
                //   `BATCH_POLICY_MISSING`（缺有效策略）与 `BATCH_POLICY_CONFLICT`（无合法切分）
                //   同属 **NonRepairable / HardFailure**：除登记外写入**硬失败表**，
                //   Phase4 据此**禁止进入普通 Local Repair**（§五：Phase4 不得绕过 Min/Max 硬约束），
                //   Phase5 据此给出口 Reason（§十二：C 桶无有效策略 ⇒ `BATCH_POLICY_MISSING`、0 FinalTask）。
                var failureReason = formation.IsMissingPolicy ? "BATCH_POLICY_MISSING" : "BATCH_POLICY_CONFLICT";
                result.BatchPolicyHardFailures[demand.LogicalDemandKey] = failureReason;
                // AUD-1-006：`formation.IsPiContractPending` ⇒ B-010 保守兜底**适用条件成立但前置事实缺失**
                //   ⇒ 原因文本自带 `B010_PI_QUANTITY_CONTRACT_PENDING`（与笼统「无策略」可区分）。
                //   出口码仍为 `BATCH_POLICY_MISSING`：ReasonCode 值域是**冻结封闭集**（`PhaseThreeDiagnostics`
                //   权威 15 码），1号位 **不新增码**；契约待核信息走原因文本 / 报告，不改冻结值域。
                if (formation.IsPiContractPending)
                {
                    // 2026-11-27（0号位 §二·02）：PI 合法量未知 ⇒ **单列**，不得计入「策略缺配」。
                    result.BatchPolicyPiContractPendingDemandKeys.Add(
                        $"[{demand.LogicalDemandKey}] {formation.ConflictReason}");
                }
                else if (formation.IsMissingPolicy)
                {
                    result.BatchPolicyMissingDemandKeys.Add($"[{demand.LogicalDemandKey}] {formation.ConflictReason}");
                }
                else
                {
                    result.BatchPolicyConflicts.Add($"[{demand.LogicalDemandKey}] {formation.ConflictReason}");
                }
                continue;
            }

            // P0-02：Merge 的**正式控制源 = ⑧块 Batch Policy.AllowMerge**（0号位 (7).md §五：「不能出现
            //   Batch Policy 禁止 Merge，但旧全局参数允许，就仍然 Merge」）。有策略 ⇒ 以策略为准；无策略 ⇒ 回落旧全局参数（零回归）。
            //   本判据与批数无关 ⇒ 提到候选择优之前（择优需要它）。
            var mergeAllowed = batchPolicy?.AllowMerge ?? request.StrategySnapshot.Parameters.AllowMerge;

            // ═══ P1-01（0号位 2026-10-09 第三轮复审 §二 → 2026-10-09《APS_V1_2_20261009.md》§三 P1-01）═══
            //   上一轮已把 `AUTO` 从「只在 `ScheduleDemandOperations` 内本地解析」提到「进入批/路由择优之前
            //   自决一次」；本轮复审指出该整改**仍不完整**：自决所用工序集是
            //   `plannedCandidates.First(p => p.Ops.Count > 0).Ops`（输入顺序上的第一条 Path）⇒ 用一个由任意
            //   首条外推的方向套所有 Batch / Route。详见下方整改说明。
            // ── P1-01 整改（0号位 2026-10-09《APS_V1_2_20261009.md》§三 P1-01）──
            //   复审判词（成立）：旧实现取 `plannedCandidates.First(p => p.Ops.Count > 0).Ops` 解析**一个**
            //   `resolvedDirection` 再传给所有 Batch / Route ⇒ 方向由**输入顺序上的第一条 Path** 外推全路由。
            //   而 Slack 判据（`DUE_TIGHT`/`DUE_LOOSE`）依赖该候选的**总标准工时**，两条合法 Route 工时不同
            //   即可让一条判 FORWARD、另一条判 BACKWARD ⇒ **候选比较结果随候选输入顺序漂移**。
            //   （旧注释「取首条不改变方向判据的语义」与此实现自相矛盾，已删除。）
            //
            //   整改分两层，职责不同、互不替代：
            //     ① **需求级方向**（本处）= 仅作**登记回落**与批方案层兜底。工序输入取**规范首候选** ——
            //        按 `(RouteCode, PathId)` 序排序后的首条（**与输入顺序无关**），不再是「任意第一 Path」。
            //     ② **候选/批级方向**（`RunBatchPlan` 试排与落定内）= 每条候选路径按其**自身工序**解析
            //        （见 `ResolveDirectionForOps`），参与候选评分，并由**胜出候选自己的方向**落定。
            var canonicalCandidate = plannedCandidates
                .Where(p => p.Ops is { Count: > 0 })
                .OrderBy(p => p.Key.RouteCode, StringComparer.Ordinal)
                .ThenBy(p => p.Key.PathId)
                .FirstOrDefault();

            var resolvedDirection = direction;
            if (resolvedDirection == SchedulingDirectionResolver.Auto && canonicalCandidate.Ops is { Count: > 0 })
            {
                var decision = SchedulingDirectionResolver.Resolve(
                    actualDemand,
                    canonicalCandidate.Ops,
                    constraints,
                    request.PlanningStart,
                    dynamicMaterialFloor,
                    demandGoal: actualDemand.DemandGoal);
                resolvedDirection = decision.Direction;

                // ── P1-02（复审 §二）：缺口经**既有合法追溯通道**（`SolveTraceNote`）表达 ──
                //   复审判词：「`DEMAND_GOAL_ABSENT` 只加到 `Decision.Signals`，未写入 `SolveTraceNotes`」
                //   ⇒ 「生产路径恒记 DemandGoal 缺失」只对内部计算对象成立，**不等于**用户/日志可见证据。
                //   处置：仅当该信号出现时写一条 trace。`ReasonCode` 位承载的是**决策说明层**取值 ——
                //     与 `:1909` 附近 Setup 的 `ExplanationType` **同一先例**，**不是**冻结字典
                //     `ScheduleExplanationFact.ReasonCode`（0号位 Q4：决策说明不进 ReasonCode 体系）
                //     ⇒ **未自造 ReasonCode 枚举**（取值直接复用 Resolver 的既有信号常量）。
                //   体积：每个 AUTO 需求至多一条。**2026-10-13 就地更正**：取值链**已投产**
                //     （2号位 `PeggingOrchestrator.FillDemandGoalsAsync`，`:250` 调用；`LogicalProductionDemand.DemandGoal`
                //     自述「当前恒 null」段已作废）⇒ 本信号**不再是系统性缺口**，只在**该需求血缘无法唯一确定**时出现
                //     （2号位 判据：跨厂 SH 留空 + 诊断；订单主档缺行等留 null + Warning）⇒ 出现即**个案输入缺口**，须逐案查。
                if (decision.Has(SchedulingDirectionResolver.SignalDemandGoalAbsent))
                {
                    constraints.TraceNotes.Add(new SolveTraceNote
                    {
                        Key = actualDemand.LogicalDemandKey,
                        ReasonCode = SchedulingDirectionResolver.SignalDemandGoalAbsent,
                        Message = "Direction 自决（B-005）缺 DemandGoal 取值（该需求血缘未唯一确定／跨厂 SH 未落地）：" + decision.Reason,
                        Level = "Warning"
                    });
                }
            }

            // ── Phase5 衔接（0号位 2026-10-09《未命名的Markdown文件 (3)(1).md》§一 第 3 行）──
            //   复审判词：Phase5 的空隙压实 / Setup 序列优化**仍按 Run 级原始值**判 FORWARD，
            //     即使 AUTO 内部已判为 FORWARD 也不会进入这两项优化 ⇒ 与 Phase2 的逐需求方向**脱节**。
            //   处置：把**本需求自决后的方向**登记到 `ConstraintContext`，Phase5 据此按需求粒度门控
            //     （**不另建求解器**、**不重算**——重算会因缺 Phase2 的试排上下文而漂移）。
            //   零回归：Run 级 FORWARD/BACKWARD ⇒ 此处登记的即原值，Phase5 判定与整改前逐字一致。
            constraints.ResolvedDirections[actualDemand.LogicalDemandKey] = resolvedDirection;

            // ── P1-01（0号位 2026-10-07《未命名的Markdown文件 (7).md》§八）：有界优化候选择优 ──
            //   结构上有界候选（≤5）：合法不拆 / 合法 2 批 / 合法 3 批 / Preferred 附近切分；
            //   受**技术预算** `SolverBatchBudget` 上限约束（只收不放，不新增业务默认值）。
            //   ⚠ AUD-1-005：预算**取自 `ResolveSolverBatchBudget(request)`**（正式参数版本载体 / 1号位 版本化
            //     安全默认），**不再读业务 `batchPolicy` 的 `MaxOptimizationSplitCount` / `MaxBatchCandidates`**。
            //   候选 == 1（V1 常态：无策略 / A/B / 唯一合法批数）⇒ **不进入择优**，与既有逐字一致（零回归）。
            //   择优复用**已有的** Direction + Routing + Resource + Calendar + Setup 联合评价（`RunBatchPlan` 试跑），
            //   四层目标 + 批数 tiebreak；**无改善时基线（nMin）胜出** ⇒ 既有行为不被改写。
            var planEnumerate = EnumerateLegalBatchPlanCandidatesWithBudget(
                actualDemand, batchPolicy, formation, ResolveSolverBatchBudget(request));
            var planCandidates = planEnumerate.Candidates;
            var budgetOmittedCandidates = planEnumerate.OmittedByBudget;
            // 2026-11-09 Step 1（专家 Q4）：候选形状直方图。只累加计数，不改候选、不改选择。
            Phase2WindowProfiler.RecordCandidateShape(planCandidates.Count);
            // 2026-10-20 性能（第二刀）：批方案择优**已经**在克隆缓冲上把胜出方案完整跑过一遍
            //   ⇒ 把那份试排状态留到落定阶段直接采纳，不再在真实表上重跑（见下方落定段注释）。
            BatchPlanTrialState? pickedBatchPlan = null;
            if (planCandidates.Count > 1)
            {
                pickedBatchPlan = SelectBestBatchPlan(
                    planCandidates, actualDemand, plannedCandidates, direction, constraints,
                    resourceOccupancy, result.ScheduledTasks, allocationTaskShare, demandByKey,
                    request, dynamicMaterialFloor, stageOverlap, mergeAllowed, batchPolicy,
                    cancellationToken,
                    effectiveStartStageByCandidate: effectiveStartStageByCandidate);
                formation = pickedBatchPlan.Formation;
            }

            // ── R-1/R-2（2026-10-12，B-011）：**经济软区间偏离**登记（**纯观测**，不参与判定）──
            //   经济 Min/Max 是**软优化输入**（03 §60 / 07 §4651）⇒ 偏离只登记、**不**判冲突；
            //   让「经济软参数被如实消费」可观测（10 §19「只有一种合法选择时记录限制来源」）。
            RecordEconomicBatchDeviation(actualDemand, batchPolicy, formation);

            var batches = formation.Batches;

            // v2.21 §3.1-3：需求级已记「共享供给不足」且最终方案只有一批（不可拆）⇒ 仍按原口径阻断；
            //   多批时让批循环逐批判断（每批按自己的实际净量求下界），合法部分得以保留。
            if (sharedSupplyUnreachedDeferred && batches.Count <= 1)
            {
                result.UnscheduledDemandKeys.Add(actualDemand.LogicalDemandKey);
                RecordPhase2Block(constraints, actualDemand.LogicalDemandKey,
                    Phase2BlockCodes.SharedSupplyUnreached,
                    Phase2BlockCodes.SharedSupplyUnreached,
                    Phase2BlockEvidence.FactInput,
                    text: "Phase2 出口=P2_SHARED_SUPPLY_UNREACHED：按业务顺序累计必要量超过可证明共享供给总量，"
                          + "且批方案只有 1 批（不可拆）⇒ 不产计划（局部未闭合，不用全量完工/技术顺序放行）。");
                continue;
            }

            // 批键登记 ⇒ Phase4 **逐批**修复时按本批键复用同键
            //（`PhaseFourLocalRepair.ExpandRepairUnits` 读本表 + `ExecutionBatchPlans`；
            //  局部修复不得把同一执行批劈成两个键，也不得把 Batch-002 写回 Batch-001 的键）。
            //  P1-01：登记**在候选择优之后** —— 登记的必须是**最终选中**批方案的批键与批数量。
            constraints.ExecutionBatchDraftKeys[actualDemand.LogicalDemandKey] =
                batches.Select(b => b.BatchDraftKey).ToList();

            constraints.ExecutionBatchPlans[actualDemand.LogicalDemandKey] = batches
                .Select(b => new LPS.APS.Scheduling.Solvers.ExecutionBatchPlanEntry(
                    b.BatchDraftKey, b.NetOutputQty, b.PlannedProcessQty))
                .ToList();

            // ── 0号位 v1.7（2026-11-19）：登记**最终选中批方案**的原始净量（键 = 执行批键）──
            //   必须登记在候选择优**之后**（此处）：试排候选会跑不同批数、同序号批的原始量不同，
            //   若在 `RunBatchPlan` 内登记，落选的试排可能覆盖最终值 ⇒ 合批与 Phase5 会读到错的 Q_raw。
            foreach (var b in batches)
            {
                constraints.RawBatchNetByExecutionBatchKey[b.BatchDraftKey] = b.EffectiveRawNet;
            }

            // 多批时**禁止 Merge**（判据在 `RunBatchPlan` 内：`mergeAllowed && !multiBatch`）。
            // 2026-10-19 四次定位：这是 `RunBatchPlan` 的**第 2 个调用点**（另一个在 `SelectBestBatchPlan` 内、
            //   已埋为 `BatchPlanTrial`）。16k 档实测 `RunBatchPlan总次数=13,105`、`BatchPlanTrial=9,366`
            //   ⇒ 本项 ≈ 3,739 次。
            // 2026-10-20 第二刀：**只有「批方案候选 == 1」时才真正跑**（此时 `SelectBestBatchPlan` 未被调用，
            //   没有可采纳的试排状态）；候选 > 1 时改为采纳胜者状态，本埋点退化为采纳本身的成本。
            //   实测落地：16k 档 `LandingRun` 49,953 ms → 1,051 ms。
            // v2.21 §3.1-3：本方案内**逐批实际预留**（仅需求级闸被推迟时用它提交，避免与既有口径双计）。
            var batchSupplyCommitted = new Dictionary<string, decimal>(StringComparer.Ordinal);
            // 0号位 v2.23 §2.1：逐批检查时选中的**逐来源份额**（与上面同源，提交点不得重推）。
            var batchSupplyCommittedDetails = new Dictionary<(string ChildKey, string SourceId), decimal>();

            long swLanding = SolverDiagnostics.HotspotStart();
            BatchPlanRunOutcome outcome;

            // ── 0号位 v2.29 §2.3（2026-12-09）：**采纳之前**先核共享供给明细同源 ──
            //   旧顺序是「先采纳（任务/占用/份额/时间线/选路五样整表替换）→ 再核明细」；
            //   不通过时只能拒账，**退不回已采纳的任务** ⇒ 做不到「多边一错整候选撤销」。
            //   现在把校验提前：不通过 ⇒ **整候选一处不采纳**，本需求按真实 U 保留。
            //   ⚠ 只对候选分支可用（明细随候选试排产出）；直跑分支仍走下方现有校验（残余，如实登记）。
            string? preAdoptRefusal = null;
            if (pickedBatchPlan is not null)
            {
                preAdoptRefusal = ValidateSharedCommitDetails(
                    pickedBatchPlan.Reservations,
                    pickedBatchPlan.ReservationDetails,
                    sharedSupplyReservations,
                    sharedSupplyReservationDetails,
                    ReservationScaleFor(demand, batches, pickedBatchPlan.Outcome));
            }

            if (pickedBatchPlan is not null && preAdoptRefusal is null)
            {
                // ── 2026-10-20 性能（第二刀）：**采纳胜出批方案的试排状态**，取代「在真实表上再跑一遍」 ──
                //   旧实现：`SelectBestBatchPlan` 已把胜出候选在**克隆缓冲**上完整跑过（`RunBatchPlan`），
                //     但只返回方案本身、把跑出来的状态丢掉 ⇒ 回到这里在真实表上从头重跑同一个批方案。
                //     实测 16k 档 `LandingRun` = 49,953 ms / 3,739 次（占 Phase2 的 30.8%），其中属于
                //     「批方案候选 > 1」的这部分是纯粹的重复劳动。
                //   等价性：各候选试排**都从同一份真实快照出发**（`scheduledTasks` / `allocationTaskShare` /
                //     `resourceOccupancy` 在试跑循环内不被改写，逐候选各自克隆）⇒ 胜出候选那次试排
                //     与「在真实表上跑同一批方案」内容逐字相同，只差对象身份。
                //   `constraints` 侧只有两个可写字段参与（全文件 grep：`ProductTimeline` / `TraceNotes`），
                //     两者都在 `SelectBestBatchPlan` 内隔离/回滚，此处按胜者补回。
                // 2026-10-20 二十八刀：这里才是**真表**的整表替换点（`pickedBatchPlan` 的采纳）。
                //   批分组索引缓存只跟真表，若不在这一处对齐，真表换完之后缓存与真表永久错位
                //   ⇒ 之后每一次试排副本的「前缀 + 尾巴」校验全部落空 ⇒ 每次都独立建（实测 17,774 次 × 937 µs）。
                // 2026-10-27 四十七刀「共享底表」分支**已撤销**（当日 A/B：吞吐 −18%~−27%，见池上方结论）
                //   ⇒ 这里恢复为唯一的整表替换路径。
                // ── 2026-11-06 P2-A（0号位《Phase2源码级性能优化明确实施指令 v2.0》§三）──
                //   原写法：无论胜出方案是否只是「原 Task 不变 + 本需求新增若干」，都对全部历史 Task
                //     做 `Clear() + AddRange()` 整表替换 —— 表越长越贵，而内容上往往只是纯追加。
                //   新写法：先做一次保守判定（不满足就走旧路径）——
                //     ① 胜者表长度 ≥ 旧表长度；② 旧表与胜者表的**前缀逐引用同序**（`SameReferences` 向量化比对）。
                //     两条都成立 ⇒ 只把 `winner[oldCount..]` 追加到**原 List 对象**上。
                //   等价性：前缀逐引用相同 ⇒ 追加后的内容与 `Clear+AddRange` 的**逐位相同**（元素身份、次序一致）；
                //     唯一差别是不换 List 对象、不做整表搬运。任务对象本身是否被就地改过都不影响结论 ——
                //     前缀是同一批对象引用，改没改两边看到的内容都一样。
                //   索引：`TryReconcileBatchGroupsBeforeReplace` 已有「新表 = 快照 + 尾巴」快路径，
                //     会在下面这次调用里把新尾巴加进桶与快照；它**不改归属表**（`_batchGroupsSnapshotOwner`
                //     仍指向这个真表）⇒ 追加后索引与真表仍一致。
                //   不满足上面两条 ⇒ 原封不动走旧路径（`Clear + AddRange`），行为与改前逐字一致。
                //   ⚠ 仅 Task 表走快路径；份额表 / 资源占用 / ProductTimeline / TraceNotes / 选路 /
                //     数量与时间链全部照旧在下面按原逻辑采纳（0号位 §三.4 明确要求）。
                var oldTaskCount = result.ScheduledTasks.Count;
                var winnerTasks = pickedBatchPlan.Tasks;
                // B-01：前缀逐引用比对是 O(表大小)，每需求一次 ⇒ 单独计时
                long swPureAppendCheck = SolverDiagnostics.HotspotStart();
                var pureAppend = IsOuterAdoptPureAppend(result.ScheduledTasks, winnerTasks);
                SolverDiagnostics.HotspotEnd(swPureAppendCheck, SolverDiagnostics.Hotspot.LandingPureAppendCheck);

                long swOuterAdopt = SolverDiagnostics.HotspotStart();

                long swAdoptReconcile = SolverDiagnostics.HotspotStart();
                var adoptAligned = TryReconcileBatchGroupsBeforeReplace(
                    result.ScheduledTasks, winnerTasks);
                SolverDiagnostics.HotspotEnd(swAdoptReconcile, SolverDiagnostics.Hotspot.BatchGroupAdoptReconcile);

                if (pureAppend)
                {
                    for (int i = oldTaskCount; i < winnerTasks.Count; i++)
                    {
                        result.ScheduledTasks.Add(winnerTasks[i]);
                    }
                }
                else
                {
                    result.ScheduledTasks.Clear();
                    result.ScheduledTasks.AddRange(winnerTasks);
                }

                SolverDiagnostics.HotspotEnd(swOuterAdopt, SolverDiagnostics.Hotspot.OuterAdopt);
                SolverDiagnostics.CountOuterAdopt(pureAppend, oldTaskCount, winnerTasks.Count - oldTaskCount);

                // 对齐失败 ⇒ 在**真表已换好之后**重建成「镜像真表」的那份（与改前同价，且把归属绑回真表）。
                //   重建本身走的是同一套前缀校验：恰好能增量就走增量，不能就整表重建。
                if (!adoptAligned)
                {
                    // B-01：索引重建（仅对齐失败时进入），整表 O(表大小)
                    long swIndexRebuild = SolverDiagnostics.HotspotStart();
                    BuildBatchGroupsIndex(result.ScheduledTasks, useCache: true, rebindOwner: true);
                    SolverDiagnostics.HotspotEnd(swIndexRebuild, SolverDiagnostics.Hotspot.LandingIndexRebuild);
                }

                // ── 份额表回填（引用保护是**防御性**的，当前恒不触发）──
                //   `SelectBestBatchPlan` 里 `trialShares` **无条件** `CloneShares(...)`（不做别名）
                //   ⇒ `pickedBatchPlan.Shares` 永远是独立克隆，下面的 `ReferenceEquals` 恒为 false。
                //   保留守卫的理由：若将来有人把那处也改成别名（本文件历史上确实这么干过 ——
                //   `RunBatchPlan` 内部的 `trialShares` 就有别名分支），这里会**静默清空**份额表
                //   （`Clear()` 后 `foreach` 遍历的是已清空的同一张表，一条也回填不到，且不留任何字）。
                // ── 2026-11-10 B-01：**份额整表回填分账**（纯观测）──
                //   上面那个 `ReferenceEquals` 守卫自带注释「当前恒不触发」⇒ 这段几乎是每需求必跑，
                //   形状 O(表大小) × O(需求数)，是 `LandingRun` 里最可疑的一块。先把它的价码量出来。
                long swShareRefill = SolverDiagnostics.HotspotStart();
                if (!ReferenceEquals(pickedBatchPlan.Shares, allocationTaskShare))
                {
                    allocationTaskShare.Clear();
                    foreach (var kv in pickedBatchPlan.Shares)
                    {
                        allocationTaskShare[kv.Key] = kv.Value;
                    }
                }
                SolverDiagnostics.HotspotEnd(swShareRefill, SolverDiagnostics.Hotspot.LandingShareRefill);

                // ── 2026-11-10 B-01 第二刀：**只回灌 COW 脱钩过的键** ──
                //   原来是无条件 `resourceOccupancy.Clear()` + 遍历整份副本重写 ——
                //   实测（20k 档）这一步占 LandingRun **71.8%（3,455 ms）**，是首刀之后的最大一块。
                //   为什么可以只回灌增量：`pickedBatchPlan.Occupancy` 是 `TrialOccupancy`，
                //     它 `base(source)` 浅拷 ⇒ **未 COW 脱钩的键与真表同一 List 引用、内容本就未变**；
                //     试排期间真表也不被改写 ⇒ 只有 `Touched` 里的键需要写回。
                //   这与 `BatchAdopt` 路径（`:3077` 起的「只回灌增量」）是**同一条判据**，
                //     此前两条采纳路径一套用增量、一套用整表，现在统一。
                //   ⚠ **绝不能保留 `Clear()`** —— 那会把没进增量的键一并抹掉（`:3082` 的原注释警告）。
                // ── 2026-11-11 B-01 第三刀：**已回退** ──
                //   曾尝试「只回灌 COW 脱钩过的键」（靠 `TrialOccupancy.Touched`），
                //   但 `EnsureOwnedCore` 对**新键**分支直接 `return false` 而不记录
                //   （`if (!working.TryGetValue(resourceId, ...)) return false;` —— 注释认为
                //   「新键本就本实例独占」），而这些键在真表里并不存在、落定时必须补进去。
                //   实测后果：4 个多批/Merge 用例变红
                //   （`反证9` / `C2-03d` / `M_08` / `W2_ZeroAnchor`）⇒ 占用表在真表上不完整。
                //   ⇒ 判定该方案在**不作废 `Touch` 语义、不额外记录新增键**的前提下不成立，
                //     回退为整表回填。此步占 `LandingRun` 43.1%，待有可靠增量方案再做。
                long swOccRefill = SolverDiagnostics.HotspotStart();
                resourceOccupancy.Clear();
                foreach (var kv in pickedBatchPlan.Occupancy)
                {
                    resourceOccupancy[kv.Key] = kv.Value;
                }
                SolverDiagnostics.HotspotEnd(swOccRefill, SolverDiagnostics.Hotspot.LandingOccRefill);

                constraints.ProductTimeline = pickedBatchPlan.Timeline;
                // B-01：TraceNotes 是**跨需求累积**的全量列表，每需求追加一次 ⇒ 形如 O(n²)
                long swTraceRefill = SolverDiagnostics.HotspotStart();
                constraints.TraceNotes.AddRange(pickedBatchPlan.Notes);
                SolverDiagnostics.HotspotEnd(swTraceRefill, SolverDiagnostics.Hotspot.LandingTraceRefill);

                // ── 2026-11-26：**胜者的 Phase2 自报出口正文**补回父上下文 ──
                //   候选试排各自写自己那份 `ConstraintContext.Phase2BlockedDetails`（克隆出来的），
                //   父上下文全程不被候选触碰 ⇒ 不补回的话**诊断会整体消失**（比串方案更糟）。
                //   只回填**本需求这一条**（而不是整表遍历）：该表按需求键隔离，
                //   本需求只会有自己那一条，避免每需求一次 O(全局大小) 的整表拷贝。
                if (pickedBatchPlan.BlockedDetail is string winnerDetail)
                {
                    constraints.Phase2BlockedDetails[demand.LogicalDemandKey] = winnerDetail;
                }

                // 2026-12-04（I-07）：结构化诊断同样只回填胜者这一条（文本+字段同源同键）。
                if (pickedBatchPlan.BlockedDiagnostic is { } winnerDiagnostic)
                {
                    constraints.Phase2BlockDiagnostics[demand.LogicalDemandKey] = winnerDiagnostic;
                }

                // 选路登记：试跑写进的是**一次性副本**（不污染真表）⇒ 胜者那份补回真表。
                //   副本在候选试跑前是真实表的逐字拷贝、循环内真实表不被改写 ⇒ 整表回填 = 回填增量。
                // B-01：这两张选路登记表若为跨需求全量，则每需求一次遍历 = O(全局大小)
                long swRouteRefill = SolverDiagnostics.HotspotStart();
                foreach (var kv in pickedBatchPlan.ChosenBatchRoutePaths)
                {
                    constraints.ChosenBatchRoutePaths[kv.Key] = kv.Value;
                }

                foreach (var kv in pickedBatchPlan.ChosenRoutePaths)
                {
                    constraints.ChosenRoutePaths[kv.Key] = kv.Value;
                }
                SolverDiagnostics.HotspotEnd(swRouteRefill, SolverDiagnostics.Hotspot.LandingRouteRefill);

                outcome = pickedBatchPlan.Outcome;

                // 0号位 v2.23 §2.1：采纳胜者时**连同它逐批选中的预留一起带过来**，
                //   否则下方提交只能按落定净量重推数量与来源（两账分叉的老毛病）。
                foreach (var kv in pickedBatchPlan.Reservations)
                {
                    batchSupplyCommitted[kv.Key] = batchSupplyCommitted.GetValueOrDefault(kv.Key) + kv.Value;
                }
                foreach (var kv in pickedBatchPlan.ReservationDetails)
                {
                    batchSupplyCommittedDetails[kv.Key] =
                        batchSupplyCommittedDetails.GetValueOrDefault(kv.Key) + kv.Value;
                }
            }
            else if (pickedBatchPlan is not null)
            {
                // 整候选拒绝（`preAdoptRefusal != null`）：**一处不采纳**，按「全部批未落定」登记，
                //   后续走既有 U 出口；不写任务 / 占用 / 份额 / 时间线 / 选路，也不提交任何预留。
                var refusedIndices = new List<int>(batches.Count);
                for (var i = 0; i < batches.Count; i++) refusedIndices.Add(i);
                outcome = new BatchPlanRunOutcome(
                    BatchFailed: true,
                    NewTasks: new List<FinalTaskDraft>(),
                    SetupTotal: 0m,
                    Completion: DateTime.MinValue,
                    FailedBatchIndex: 0,
                    Direction: direction,
                    BatchDirections: new Dictionary<string, string>(StringComparer.Ordinal),
                    MergedTargets: Array.Empty<(string DemandKey, DateTime Start, DateTime End)>(),
                    FailedBatchIndices: refusedIndices,
                    LandedBatchIndices: Array.Empty<int>());
            }
            else
            {
                // ── 2026-11-10 B-01：**分支 B 分账**（纯观测）──
                //   没有胜出批方案 ⇒ 在真实表上从头跑一遍完整排程，**这一支才是真找槽**。
                //   与分支 A 的「采纳搬运」性质完全不同，必须分开计时才能回答
                //   「LandingRun 的 71.6% 到底花在排程还是花在搬运」。
                long swRunDirect = SolverDiagnostics.HotspotStart();
                outcome = RunBatchPlan(
                    batches, actualDemand, plannedCandidates, direction, constraints,
                    resourceOccupancy, result.ScheduledTasks, allocationTaskShare, demandByKey,
                    request, dynamicMaterialFloor, stageOverlap, mergeAllowed,
                    constraints.ChosenBatchRoutePaths, constraints.ChosenRoutePaths,
                    reservationSink: batchSupplyCommitted,
                    reservationDetailSink: batchSupplyCommittedDetails,
                    cancellationToken: cancellationToken,
                    effectiveStartStageByCandidate: effectiveStartStageByCandidate);
                SolverDiagnostics.HotspotEnd(swRunDirect, SolverDiagnostics.Hotspot.LandingRunDirect);
            }

            SolverDiagnostics.HotspotEnd(swLanding, SolverDiagnostics.Hotspot.LandingRun);

            // P1-01：登记**实际落定**方向（= 胜出候选自己的方向），供 Phase5 逐需求门控与出口追溯。
            //   覆盖上方 `:542` 的需求级回落值 —— 二者仅在 `AUTO` 且候选 lead 不同时才可能不同，
            //   此时**真实落定**的方向才是权威（复审 §五.4「候选比较与真实落定同方向」）。
            constraints.ResolvedDirections[demand.LogicalDemandKey] = outcome.Direction;

            // ── NEW-P1-01：登记**逐执行批**落定方向（批键 → 方向）──
            //   Phase5 按 Task 的 `ExecutionBatchDraftKey` 消费本表（`IsForwardTask`），
            //   需求级 `ResolvedDirections` 降为**回落**（Task 无批键 / 批键未登记时用）。
            //   单批时两表同向 ⇒ Phase5 判定与整改前逐字一致（零回归）。
            foreach (var kv in outcome.BatchDirections)
            {
                constraints.ResolvedBatchDirections[kv.Key] = kv.Value;
            }

            var demandTasksAll = outcome.NewTasks;
            var batchFailed = outcome.BatchFailed;

            // ── 2026-12-04（Q11）：数量闸预留的提交/撤销 ──
            //   有真实落定（Task 或 Merge）⇒ 合并回全局（部分落定按**保守上界**保留全额预留，
            //   宁可多挡，不放大可用量）；**零落定 ⇒ 丢弃本次预留**，后续父件仍可消费。
            // 提交比例（Q11「部分合法提交只扣合法份额」）：
            //   · 全成功 / 有 Merge 落定 ⇒ 1.0；
            //   · 部分落定 ⇒ 已落定批净量 / 需求净量（0..1）；
            //   · 零落定 ⇒ 0（整体撤销）。
            var reservationScale = ReservationScaleFor(demand, batches, outcome);

            CommitQuantityReservations(childConsumedByParents, quantityReservations, reservationScale);

            // ── 0号位 v2.24 §2.1-2（2026-12-08）：共享供给提交必须与检查**同一份明细** ──
            //   ① 逐批闸实际成功批的预留（`batchSupplyCommitted` + 明细）优先：它天然是
            //      「每个合法批各自取的真实来源」，不需要按需求净量比例缩放，也不需要 FIFO 重推；
            //   ② 明细缺失 / 合计与预留不符 ⇒ **明确拒绝提交**（不伪造来源、不把无料 Task 记成已占），
            //      记 `K06_RESERVATION_DETAIL_MISMATCH`，未排量按真实 U 保留；
            //   ③ 只有在完全没有逐批预留时，才回落需求级预留（同样做合计校验）。
            void CommitSharedSupplySlices(string childKey, IEnumerable<(string SourceId, decimal Qty)> slices)
            {
                var committed = 0m;
                foreach (var slice in slices)
                {
                    if (slice.Qty <= 0m) continue;
                    var sourceKey = (childKey, slice.SourceId);
                    constraints.SharedSupplyConsumedBySource[sourceKey] =
                        constraints.SharedSupplyConsumedBySource.GetValueOrDefault(sourceKey) + slice.Qty;
                    var parentSourceKey = (demand.LogicalDemandKey, childKey, slice.SourceId);
                    constraints.SharedSupplyCommittedByParentSource[parentSourceKey] =
                        constraints.SharedSupplyCommittedByParentSource.GetValueOrDefault(parentSourceKey) + slice.Qty;
                    committed += slice.Qty;
                }

                constraints.SharedSupplyConsumedQty[childKey] =
                    constraints.SharedSupplyConsumedQty.GetValueOrDefault(childKey) + committed;
                var committedEdgeKey = (demand.LogicalDemandKey, childKey);
                constraints.SharedSupplyCommittedByEdge[committedEdgeKey] =
                    constraints.SharedSupplyCommittedByEdge.GetValueOrDefault(committedEdgeKey) + committed;
            }

            // ── 0号位 v2.29 §2.3：**先核完整写集，再写** ──
            //   改前：逐子件「明细缺失 / 合计不符 ⇒ 留痕后 continue、其余照写」⇒ 落下**半本账**；
            //     后续父件按分叉的账算业务前缀与齐套时点，等于把错误静默传下去。
            //   改后：两趟。本段是第①趟（只校验、不写）；任一条不满足 ⇒ 四账**整份不提交**，
            //     只留一条汇总拒绝。第②趟（写入）由下方两个循环在 `sharedCommitRefusal` 为空时执行。
            //   ⚠ 任务级撤销（`outcome.NewTasks` 已并入 `result.ScheduledTasks`）本段**未做** ——
            //     P2 侧没有「胜出批整体 undo」的现成契约，不猜；如实登记为剩余。
            var sharedCommitRefusal = preAdoptRefusal ?? string.Empty;
            if (sharedCommitRefusal.Length == 0)
            {
                // 判定与「采纳前预校验」「单批闸」**同一份实现**（0号位 v2.29 §2.3「统一判据」），
                //   不再在此重复写第三遍。
                sharedCommitRefusal = ValidateSharedCommitDetails(
                    batchSupplyCommitted, batchSupplyCommittedDetails,
                    sharedSupplyReservations, sharedSupplyReservationDetails,
                    reservationScale) ?? string.Empty;
            }

            if (sharedCommitRefusal.Length > 0)
            {
                constraints.TraceNotes.Add(new SolveTraceNote
                {
                    Key = demand.LogicalDemandKey,
                    ReasonCode = "K06_RESERVATION_DETAIL_MISMATCH",
                    Level = "Warning",
                    Message = sharedCommitRefusal
                              + " ⇒ 本次共享供给预留**整份不提交**（四账一本不动，不留半本账）；未排量按真实 U 保留。"
                });
            }

            var sharedSupplyCommittedChildren = new HashSet<string>(StringComparer.Ordinal);
            if (sharedCommitRefusal.Length == 0)
            foreach (var reservation in batchSupplyCommitted)
            {
                if (reservation.Value <= 0m) continue;
                var batchSlices = batchSupplyCommittedDetails
                    .Where(kv => kv.Value > 0m
                                 && string.Equals(kv.Key.ChildKey, reservation.Key, StringComparison.Ordinal))
                    .Select(kv => (SourceId: kv.Key.SourceId, Qty: kv.Value))
                    .ToList();
                var batchSliceSum = 0m;
                foreach (var s in batchSlices) batchSliceSum += s.Qty;

                if (batchSlices.Count == 0 || Math.Abs(batchSliceSum - reservation.Value) > 0.0001m)
                {
                    constraints.TraceNotes.Add(new SolveTraceNote
                    {
                        Key = demand.LogicalDemandKey,
                        ReasonCode = "K06_RESERVATION_DETAIL_MISMATCH",
                        Level = "Warning",
                        Message = $"逐批共享供给预留与来源明细不同源（子件 {reservation.Key}：预留 {reservation.Value}，明细合计 {batchSliceSum}）"
                                  + " ⇒ 本子件不提交预留；未排量按真实 U 保留。"
                    });
                    continue;
                }

                CommitSharedSupplySlices(reservation.Key, batchSlices);
                sharedSupplyCommittedChildren.Add(reservation.Key);
            }

            // 共享供给台账预留（**无逐批明细时**的回落路径）：
            // 与数量闸同一比例（零落定 0 / 部分 landed÷Q / 全落定 1），
            // 并按**实际供给来源**逐条归属（0号位 v2.16 §3「不是通用比例」）。
            if (sharedCommitRefusal.Length == 0 && sharedSupplyReservations.Count > 0 && reservationScale > 0m)
            {
                foreach (var reservation in sharedSupplyReservations)
                {
                    // 已由逐批明细提交过 ⇒ 不重复提交。
                    if (sharedSupplyCommittedChildren.Contains(reservation.Key)) continue;

                    var take = reservation.Value * reservationScale;
                    if (take <= 0m) continue;

                    // ── 0号位 v2.23 §2.1：提交**检查时选中的那批来源** ──
                    //   旧实现用 `skip=已消费总量` 做 FIFO 重推：检查说「A 占 S1 40」，
                    //   提交却落成「S1 20 + S2 20」，时点与账本当场分叉。
                    //   部分落定时按预留明细的**顺序前缀**截取（不是按比例摊到每个来源）：
                    //   34 落在「首批 50」这一个来源上就只动那一个，不许摊成 17+17。
                    // 按**供给时间序**前缀截取（明细字典是插入序，这里再按 timeline 位置显式排序，不依赖实现细节）。
                    // 0号位 v2.28 §一（甲）/ v1.47 §2.2「P2/P4/P5 使用一致约束」：
                    //   提交时的时间线必须与**检查时**同源。检查路径（`TryComputeEdgeFloors`）已传 constraints，
                    //   这里若漏传，就少了「必要 Stage 无工序 ⇒ 前段产出 + 适用 LT」那批 TASK 事件
                    //   ⇒ `timeIndex` 缺项、前缀截取按另一份时间轴走，正是 v2.23 §2.1 要杜绝的
                    //   「检查说占 S1、提交落到别处」。
                    var timelineForCommit = SharedSupplyLedger.BuildTimelineForDemand(
                        request, result.ScheduledTasks, reservation.Key, constraints);
                    var timeIndex = new Dictionary<string, int>(StringComparer.Ordinal);
                    for (var i = 0; i < timelineForCommit.Count; i++)
                    {
                        if (!timeIndex.ContainsKey(timelineForCommit[i].SourceId))
                        {
                            timeIndex[timelineForCommit[i].SourceId] = i;
                        }
                    }

                    var ordered = sharedSupplyReservationDetails
                        .Where(kv => kv.Value > 0m
                                     && string.Equals(kv.Key.ChildKey, reservation.Key, StringComparison.Ordinal))
                        .OrderBy(kv => timeIndex.TryGetValue(kv.Key.SourceId, out var idx) ? idx : int.MaxValue)
                        .ToList();
                    var slices = new List<(string SourceId, decimal Qty)>();
                    var leftToTake = take;
                    foreach (var kv in ordered)
                    {
                        if (leftToTake <= 0m) break;
                        var use = kv.Value < leftToTake ? kv.Value : leftToTake;
                        slices.Add((kv.Key.SourceId, use));
                        leftToTake -= use;
                    }

                    // 0号位 v2.24 §2.1-2：明细缺失/合计不符 ⇒ **拒绝提交**，不再 FIFO 兜底。
                    //   兜底会让「检查选中 S1、提交落到 S2」这种不同源悄悄成真，四账当场分叉。
                    var detailSum = 0m;
                    foreach (var kv in ordered) detailSum += kv.Value;
                    if (ordered.Count == 0 || Math.Abs(detailSum - reservation.Value) > 0.0001m)
                    {
                        constraints.TraceNotes.Add(new SolveTraceNote
                        {
                            Key = demand.LogicalDemandKey,
                            ReasonCode = "K06_RESERVATION_DETAIL_MISMATCH",
                            Level = "Warning",
                            Message = $"共享供给预留与来源明细不同源（子件 {reservation.Key}：预留 {reservation.Value}，明细合计 {detailSum}）"
                                      + " ⇒ 本子件不提交预留；未排量按真实 U 保留。"
                        });
                        continue;
                    }

                    var committed = 0m;
                    foreach (var slice in slices)
                    {
                        if (slice.Qty <= 0m) continue;
                        var sourceKey = (reservation.Key, slice.SourceId);
                        constraints.SharedSupplyConsumedBySource[sourceKey] =
                            constraints.SharedSupplyConsumedBySource.GetValueOrDefault(sourceKey) + slice.Qty;
                        // v2.22 §2.1：逐父 + 逐来源账，与上一条同点写入（P5 用它区分「谁占着哪一笔来源」）。
                        var parentSourceKey = (demand.LogicalDemandKey, reservation.Key, slice.SourceId);
                        constraints.SharedSupplyCommittedByParentSource[parentSourceKey] =
                            constraints.SharedSupplyCommittedByParentSource.GetValueOrDefault(parentSourceKey) + slice.Qty;
                        committed += slice.Qty;
                    }

                    constraints.SharedSupplyConsumedQty[reservation.Key] =
                        constraints.SharedSupplyConsumedQty.GetValueOrDefault(reservation.Key) + committed;

                    // 逐父边提交账（v2.19 §2.2）：只记真实已提交量，供后续父件的业务顺序前缀使用。
                    var edgeKey = (demand.LogicalDemandKey, reservation.Key);
                    constraints.SharedSupplyCommittedByEdge[edgeKey] =
                        constraints.SharedSupplyCommittedByEdge.GetValueOrDefault(edgeKey) + committed;
                }
            }

            // ── 需求级闸被推迟时，提交**逐批闸实际通过的那些批的预留** ──
            //   0号位 v2.23 §2.1：这里原来用「已落定批净量 × 线性比例 → 全量边必要量」重新推导数量，
            //   再用 `skip=已消费总量` FIFO 重推来源 ⇒ 与逐批检查选中的来源不是同一份。
            //   现改为直接提交 `RunBatchPlan` 在逐批成功时累计下来的那份预留（数量与来源同源）。
            // ⚠ 0号位 v2.24 §2.1-2 之后本条已**并入上方统一提交路径**：逐批预留无论闸是否被推迟
            //   都已在上面提交过一次。这里再加 `batchSupplyCommitted.Count == 0` ⇒ 恒为空循环，
            //   保证不会双记四账（原逻辑保留为历史参照，不再产生提交）。
            if (sharedSupplyUnreachedDeferred && batchSupplyCommitted.Count == 0)
            {
                if (batchSupplyCommitted.Count > 0)
                {
                    foreach (var reservation in batchSupplyCommitted)
                    {
                        if (reservation.Value <= 0m) continue;

                        var slices = batchSupplyCommittedDetails
                            .Where(kv => kv.Value > 0m
                                         && string.Equals(kv.Key.ChildKey, reservation.Key, StringComparison.Ordinal))
                            .ToList();

                        if (slices.Count == 0)
                        {
                            // 明细缺失 ⇒ 不伪造。保守起见本子件不提交（宁可少占，不虚占共享份额），留痕。
                            constraints.TraceNotes.Add(new SolveTraceNote
                            {
                                Key = demand.LogicalDemandKey,
                                ReasonCode = "K06_RESERVATION_DETAIL_MISSING",
                                Level = "Warning",
                                Message = $"逐批共享供给预留缺少来源明细（子件 {reservation.Key}，量 {reservation.Value}），"
                                          + "本子件不提交预留；未排量按真实 U 保留。"
                            });
                            continue;
                        }

                        var committed = 0m;
                        foreach (var slice in slices)
                        {
                            var childKey = slice.Key.ChildKey;
                            var sourceKey = (childKey, slice.Key.SourceId);
                            constraints.SharedSupplyConsumedBySource[sourceKey] =
                                constraints.SharedSupplyConsumedBySource.GetValueOrDefault(sourceKey) + slice.Value;
                            var parentSourceKey = (demand.LogicalDemandKey, childKey, slice.Key.SourceId);
                            constraints.SharedSupplyCommittedByParentSource[parentSourceKey] =
                                constraints.SharedSupplyCommittedByParentSource.GetValueOrDefault(parentSourceKey) + slice.Value;
                            committed += slice.Value;
                        }

                        constraints.SharedSupplyConsumedQty[reservation.Key] =
                            constraints.SharedSupplyConsumedQty.GetValueOrDefault(reservation.Key) + committed;

                        var edgeKey = (demand.LogicalDemandKey, reservation.Key);
                        constraints.SharedSupplyCommittedByEdge[edgeKey] =
                            constraints.SharedSupplyCommittedByEdge.GetValueOrDefault(edgeKey) + committed;
                    }
                }
            }

            // 批循环后的聚合。
            //   ⚠ 判据必须区分「**批失败**」与「**批以 Merge 落定**（无新 Task）」—— 后者不是失败：
            //     旧实现即「tasks==0 且 isMerged ⇒ 不标 Unscheduled」。若此处把 Merge 也当失败，
            //     需求会被误标 Unscheduled ⇒ Phase4 会把它当未排需求**整链重建**（等于把 Merge 撤销）。
            if (batchFailed)
            {
                // 任一批判失败 ⇒ 需求整体记 Unscheduled。
                //   已落定的前序批**保留**（「能排下的排下」，与「排不下不得静默丢弃」同向），
                //   需求仍进 `UnscheduledDemandKeys` 以示**未按完整执行批全部满足**。
                result.UnscheduledDemandKeys.Add(demand.LogicalDemandKey);

                // 2026-10-25 未排原因自报（2号位《单域可复现样本》§7.1）：批没落定时**把批内子出口一并带出**。
                //   本需求在批试排期间可能已由 ScheduleBackward/ScheduleForward 登记过具体出口
                //   （物料不足 / 无合格资源 / 无可用时间槽 / 空工序），此处把它接在本条之后；
                //   没有则说明批在进工序循环之前就被否（路径/批策略层）。
                constraints.Phase2BlockedDetails.TryGetValue(demand.LogicalDemandKey, out var batchInnerBlock);
                // 2026-12-02（I-07）：批外层不是根因，**批内第一拒绝+证据等级**才是最终根因；
                //   批内无登记时按技术未求解（不等于产能不足/业务无解）。
                constraints.Phase2BlockDiagnostics.TryGetValue(demand.LogicalDemandKey, out var batchInnerDiag);
                RecordPhase2Block(constraints, demand.LogicalDemandKey,
                    Phase2BlockCodes.BatchNotLanded,
                    batchInnerDiag?.RootCauseCode ?? Phase2BlockCodes.BatchNotLanded,
                    batchInnerDiag?.EvidenceLevel ?? Phase2BlockEvidence.Technique,
                    candidateRejectionCodes: batchInnerDiag is null
                        ? null
                        : new[] { batchInnerDiag.FirstRejectionCode },
                    // v1.31 I-07：预算挤掉过候选 ⇒ 标「技术预算退出」；它**不是**业务无解。
                    budgetExhausted: budgetOmittedCandidates > 0,
                    text:
                    $"Phase2 出口=P2_BATCH_NOT_LANDED：批方案共 {batches.Count} 个，"
                    + $"失败批下标=[{string.Join(",", outcome.FailedBatchIndices ?? new[] { outcome.FailedBatchIndex })}]"
                    + "（独立后批已按 v2.22 §2.3 尝试，成功批保留）"
                    + (budgetOmittedCandidates > 0
                        ? $"；技术预算挤掉 {budgetOmittedCandidates} 个候选（预算停止≠业务无解）"
                        : string.Empty)
                    + (string.IsNullOrEmpty(batchInnerBlock) ? "；批内工序级出口=未登记（批在进入工序循环之前被否）" : "；批内工序级出口=" + batchInnerBlock));

                // ── P0-03（0号位 2026-10-08《未命名的Markdown文件 (1)(1).md》§六 / §十一-2）──
                //   登记**未落定执行批身份** = 首个失败批 **及其后所有未试批**
                //   （`RunBatchPlan` 遇首个失败批即 `break` ⇒ 其后的批根本没被尝试，同属未落定）。
                //   Phase4 只能修这批；**已落定的前序批禁止重新展开** —— 否则同一批键产出第二套完整链，
                //   造成「重复生产 / 漏排 / 错误成功状态」三合一（§六）。
                var failedIndices = outcome.FailedBatchIndices
                                    ?? Enumerable.Range(outcome.FailedBatchIndex, batches.Count - outcome.FailedBatchIndex)
                                        .Where(i => i >= 0 && i < batches.Count)
                                        .ToList();
                foreach (var i in failedIndices.Distinct().OrderBy(x => x))
                {
                    if (i < 0 || i >= batches.Count) continue;
                    var failedBatch = batches[i];
                    string? failedRoute = null;
                    long? failedPath = null;
                    if (constraints.ChosenBatchRoutePaths.TryGetValue(failedBatch.BatchDraftKey, out var failedKey))
                    {
                        failedRoute = failedKey.RouteCode;
                        failedPath = failedKey.PathId;
                    }

                    // 2026-11-20：失败批**试过的候选路径**如实登记到上下文 —— Phase4 取图落空时按同一顺序重试。
                    //   v2.22 §2.3：失败批不再连续，必须按批键取本批实际评过的路径（不能把首败批的路径套给后批）。
                    var attemptedPaths = outcome.FailedBatchAttemptedPathsByBatch is { } pathsByBatch
                                         && pathsByBatch.TryGetValue(failedBatch.BatchDraftKey, out var byBatch)
                        ? byBatch
                        : (i == outcome.FailedBatchIndex ? outcome.FailedBatchAttemptedPaths : null);
                    if (attemptedPaths is { Count: > 0 })
                    {
                        constraints.FailedBatchAttemptedRoutePaths[failedBatch.BatchDraftKey] =
                            new List<RoutePathKey>(attemptedPaths);
                    }

                    result.FailedExecutionBatches.Add(new FailedExecutionBatch(
                        demand.LogicalDemandKey,
                        failedBatch.BatchDraftKey,
                        failedBatch.Ordinal,
                        failedBatch.NetOutputQty,
                        failedBatch.PlannedProcessQty,
                        failedRoute,
                        failedPath));
                }

                // ── V1_4 NEW-04 回滚：需求**零落定** ⇒ 撤销本需求对 Stage 余额的占用声明 ──
                //   判据：`demandTasksAll.Count == 0` 且**无批以 Merge 落定**（有 Task 或已并入既有批
                //   = 物理占用真实存在 ⇒ **保留**登记；本账按**已形成批**累计，是**保守上界**，
                //   宁可多算占用，绝不放大可用量）。
                //   回滚按**日志身份逆序**（`RollbackTo`），与 F-01 同一纪律：登记身份、不截尾。
                if (demandTasksAll.Count == 0)
                {
                    piStageLedger.RollbackTo(ledgerMark);
                }
                else
                {
                    // ── 2026-11-26（0号位 v1.8 §2.1 本地化）：**部分落定也必须按真实状态登记** ──
                    //   已落定的前序批产出了**真实 Task** ⇒ 它们的完工时间就是这批份额最早可用时刻，
                    //   不登记会让父件读到「完成表=无」⇒ 误判缺料 ⇒ 父件永久未排且无人重评。
                    //   ⚠ 只登记**真实落定**部分：落定量 = 已落定批的 `NetOutputQty` 之和，
                    //      **不拿需求全部 Q 冒充**（防「假齐套」）；父件侧再用数量门禁判是否够。
                    var partialEnd = demandTasksAll.Max(t => t.PlannedEndTime);
                    if (!demandCompletion.TryGetValue(demand.LogicalDemandKey, out var existed)
                        || partialEnd > existed)
                    {
                        demandCompletion[demand.LogicalDemandKey] = partialEnd;
                    }

                    decimal landed = 0m;
                    if (outcome.LandedBatchIndices is { } landedIndices)
                    {
                        foreach (var i in landedIndices)
                        {
                            if (i >= 0 && i < batches.Count) landed += batches[i].NetOutputQty;
                        }
                    }
                    else
                    {
                        for (int i = 0; i < outcome.FailedBatchIndex && i < batches.Count; i++)
                        {
                            landed += batches[i].NetOutputQty;
                        }
                    }

                    demandLandedNet[demand.LogicalDemandKey] = landed;

                    ApplyMergedTargets(constraints, demandCompletion, outcome.MergedTargets);
                    RegisterDemandEarliestStart(
                        constraints, demand.LogicalDemandKey, demandTasksAll.Min(t => t.PlannedStartTime));
                    TraceCrossMaterialFloor(
                        "P2_PARTIAL", demand.LogicalDemandKey, partialEnd,
                        $"tasks={demandTasksAll.Count};batchFailed=1;landedNet={landed}");
                }

                continue;
            }

            if (demandTasksAll.Count == 0)
            {
                // 全部批均以 Merge 落定（份额已并入既有 Task，无新 Task）。
                // ── 2026-10-28（PV190 硬校验失败真因）：旧实现此处直接 `continue`、**什么都不登记** ——
                //   ① 本需求在 `demandCompletion` 里没有条目 ⇒ 父件走 `GetDynamicMaterialFloor` 时
                //      被判 `childUnavailable`（缺料）⇒ 明明有料（份额已在别人 Task 里）却被当缺料不排；
                //   ② 合批把**目标需求**那条 Task 的 End 往后延了，目标需求的父件读不到这个新值。
                //   现改为：发起方与目标需求**双方**的完工时间都按合批后的值登记。
                var mergedOwnEnd = ApplyMergedTargets(constraints, demandCompletion, outcome.MergedTargets);
                if (mergedOwnEnd is DateTime ownEnd)
                {
                    demandCompletion[demand.LogicalDemandKey] = ownEnd;
                    TraceCrossMaterialFloor("P2_DONE", demand.LogicalDemandKey, ownEnd, "tasks=0;merged=1");
                }
                else
                {
                    // ── 2026-11-26（0号位《未排案例第二批》§9「无 Task / 无 Timing / 无未排」）──
                    //   走到这里 ⇒ 本需求**既没产出 Task、也没有 Merge 落定**（`MergedTargets` 为空）
                    //   ⇒ 它在账上既不算「排上」也不算「未排」，只留一条
                    //   `DEMAND_COMPLETION_TIME_UNAVAILABLE` 的泛化注记，**无法归因**。
                    //   实测 FRL **246 条**正是此形态（例：`999634_19165`，物料 365836，净量 1，
                    //     `taskCnt=0 / uQty=0 / stageTimingCount=0 / 无未排码`，而同物料同净量的
                    //     兄弟需求 19141 / 46034 都排上了）。
                    //
                    //   处置（0号位 §4.2「打印它实际走的分支标记」）：
                    //     ① 决策说明层留痕（**不是**新 ReasonCode —— 冻结 15 码不动，本码只进 trace）；
                    //     ② 计数留痕（`P2_ZERO_TASK_NO_REASON`）。
                    //   ⚠ **不改判定语义**：本条仍按现状 `continue`、**不**加入 `UnscheduledDemandKeys`
                    //     —— 因为「批全部 Merge 但目标表为空」在语义上等价于「批形成成功、落定目标丢失」，
                    //     是否算未排需 0号位 裁；此处先让它**可被看见、可被计数**，不擅自改账。
                    SolverDiagnostics.CountPhase2ZeroTaskNoReason();
                    constraints.TraceNotes.Add(new SolveTraceNote
                    {
                        Key = demand.LogicalDemandKey ?? string.Empty,
                        ReasonCode = "P2_ZERO_TASK_NO_REASON",
                        Level = "Warning",
                        Message = "Phase2 出口=零 Task 且无未排登记（**归因缺口**）：本需求所有执行批"
                                  + $"（batches={batches.Count}）均未产出新 Task，且 `MergedTargets` 为空"
                                  + "（没有并入任何既有 Task）⇒ 在账上既不算「已排」也不算「未排」。"
                                  + $"批键={string.Join("/", batches.Select(b => b.BatchDraftKey))}；"
                                  + $"净量={demand.NetOutputQty}；StartStageCode={demand.StartStageCode ?? "(null)"}。"
                                  + "本码只作决策说明层留痕，**不是**正式 ReasonCode（冻结 15 码未扩展）。"
                    });
                }
                continue;
            }

            // 2026-10-28：先把合批落定的目标需求按**延长后**的 End 改写（目标需求自己早已登记过，
            //   不回写的话它的父件读到的仍是合批前的旧值 —— 这正是 PV190 那条 225 秒越序）。
            ApplyMergedTargets(constraints, demandCompletion, outcome.MergedTargets);

            // 块3/块4：登记本需求完成时间（所有批所有工序 Task 的最晚 End），供父件取动态物料下界。
            var demandCompletionTime = demandTasksAll.Max(t => t.PlannedEndTime);

            // ── 2026-11-30 诊断（`APS_P2_DEMAND_DUMP=<path>`；未设 ⇒ 零开销）──
            //   目的：DEPORD 定位 —— 查清「合批落定的 Task 不计入 NewTasks」是否导致
            //   `demandCompletion` 少算完工时间，以及 ApplyMergedTargets 刚写的更晚值
            //   是否被下面这行无条件赋值覆盖。纯观测，不改任何判定。
            if (DemandDumpPath is not null)
            {
                var prevEnd = demandCompletion.TryGetValue(demand.LogicalDemandKey, out var pe) ? pe : DateTime.MinValue;
                var merged = outcome.MergedTargets is { Count: > 0 }
                    ? string.Join(";", outcome.MergedTargets.Select(m =>
                        $"{m.DemandKey}:{m.End:yyyy-MM-dd HH:mm:ss}"))
                    : "-";
                try
                {
                    System.IO.File.AppendAllText(DemandDumpPath, string.Concat(
                        demand.LogicalDemandKey, "\t",
                        demandTasksAll.Count.ToString(), "\t",
                        demandCompletionTime.ToString("yyyy-MM-dd HH:mm:ss"), "\t",
                        merged, "\t",
                        prevEnd.ToString("yyyy-MM-dd HH:mm:ss"), "\t",
                        (prevEnd > demandCompletionTime ? "WOULD_SHRINK" : "ok"),
                        Environment.NewLine));
                }
                catch
                {
                    // 诊断自身故障不得影响求解
                }
            }

            demandCompletion[demand.LogicalDemandKey] = demandCompletionTime;
            demandLandedNet[demand.LogicalDemandKey] = demand.NetOutputQty;

            // 2026-10-28：登记「已排起点」—— 合批守卫据此判断父件是否**已经被排过**及其起点。
            RegisterDemandEarliestStart(
                constraints, demand.LogicalDemandKey, demandTasksAll.Min(t => t.PlannedStartTime));

            // 调试 trace（未设 APS_PHASE5_FLOOR_TRACE 时零开销）
            TraceCrossMaterialFloor(
                "P2_DONE", demand.LogicalDemandKey, demandCompletionTime,
                $"tasks={demandTasksAll.Count}");

            // P0-08：登记连续份额完成时间，供同 PI 自由份额做时间下界。
            if (actualDemand.IsContinuation && !string.IsNullOrEmpty(actualDemand.ProductionInstructionNo))
            {
                var pi = actualDemand.ProductionInstructionNo!;
                if (!continuityCompletionByPI.TryGetValue(pi, out var existing) || demandCompletionTime > existing)
                    continuityCompletionByPI[pi] = demandCompletionTime;
            }
        }

        // P0-04修复：把 Merge M:N 份额追溯返回给 Phase5，避免合批份额血缘丢失
        result.AllocationTaskShare = allocationTaskShare;
        // 2026-11-26（0号位 v1.8 §2.1）：把落定量交给 Phase4，供父件重评用同一数量门禁。
        result.DemandLandedNet = new Dictionary<string, decimal>(demandLandedNet, StringComparer.Ordinal);

        // 2026-10-25 未排原因自报：把本次 Run 登记的逐需求出口正文交给 Phase5（**只用于 TraceNote 正文**）。
        //   纯诊断 —— Phase5 用它填 `SolveTraceNote.Message`，不改任何 `Reason`、不改归属。
        //   取**副本**：字段会被 Phase4 Fallback 重跑复用，交出去的必须是本次 Run 的快照。
        result.Phase2BlockedDetails = new Dictionary<string, string>(constraints.Phase2BlockedDetails, StringComparer.Ordinal);
        // 2026-12-02（I-07）：结构化诊断与文本同源同键，同步交给 Phase4/Phase5。
        result.Phase2BlockDiagnostics = new Dictionary<string, Phase2BlockDiagnostic>(
            constraints.Phase2BlockDiagnostics, StringComparer.Ordinal);

        // ── 2026-12-02（K07 只读接入，v2.7 §3.2）：探针汇总只作诊断正文 ──
        //   默认关闭 ⇒ `_k07Probe == null` ⇒ 不发任何 TraceNote，程序集行为逐字不变。
        //   开启后也只追加一条 Info 痕迹，**不改 Reason、不改归属、不改排程结果**。
        if (_k07Probe is { Records: > 0 } k07)
        {
            constraints.TraceNotes.Add(new SolveTraceNote
            {
                Key = "(k07-probe)",
                ReasonCode = "K07_SLOT_PROBE",
                Level = "Info",
                Message = "K07 只读探针：统一原语复核 "
                          + k07.Summary()
                          + "。结论分类（0号位 v2.8 §2.1）：NoCalendar=输入硬阻断，OccupiedNoGap=当前安排冲突，"
                          + "CrossWindowSemanticsUnverified=技术未求解，InsufficientWork=已证不足。"
                          + "新旧差异**不把时间不同当冲突**：同一时刻一致 / 合法差异 / 潜在退化（需独立复核）/ "
                          + "新增可行见证 / 任一独立判非法（硬缺陷）/ 两侧无结论。"
                          + "本探针不改判定、不更新缓存/预算/占用/份额/随机序列。"
            });
        }
        _k07Probe = null;

        // ── 2026-12-02（K07 生产候选适配器，v2.8 §2.2）：适配器汇总只作诊断正文 ──
        //   默认 Off ⇒ `_k07Adapter == null` ⇒ 不发任何 TraceNote、热路径零额外调用。
        //   开启后也只追加一条 Info 痕迹；被采用的一侧是**统一原语**（不是旧路径）。
        if (_k07Adapter is { Records: > 0 } k07Adapter)
        {
            constraints.TraceNotes.Add(new SolveTraceNote
            {
                Key = "(k07-adapter)",
                ReasonCode = "K07_SLOT_ADAPTER",
                Level = "Info",
                Message = "K07 生产候选适配器（受控启用，仅合成夹具验证）：" + k07Adapter.Summary()
                          + "。采用侧=统一原语；旧路径结果只作比对计数（只读、无副作用）。"
                          + "P2 正排/倒排恒不跨窗（跨窗只在 Phase4 一次性重试），"
                          + "单窗不足但累计够 ⇒ CrossWindowSemanticsUnverified，不静默跨窗。"
                          + "本适配器不改缓存/预算/份额/随机序列；未正式启用。"
            });
        }
        _k07Adapter = null;

        // 2026-12-09（0号位 v2.30 §G6）：PI 累计账随结果交出，供检查点保全。
        //   纯只读快照（键 `PI|MaterialId|Stage`），不改账、不改任何判定。
        result.PiStageCommitted = piStageLedger.Snapshot();
        // 2026-12-16（0号位 v1.9 §6.2 / H2）：逐需求归属明细一并交给 Phase5，
        //   使「局部撤销某需求」能精确扣回 PI 账，而不是按净量瞎减、误扣同键其它需求。
        result.PiStageCommittedByDemand = piStageLedger.SnapshotByDemand();

        return result;
    }

    
    /// <summary>
    /// **调试 trace：跨物料下界实参**（2026-10-28，PV190 定位「8 个父需求早于子件完工下界」）。
    ///
    /// 只在环境变量 `APS_PHASE5_FLOOR_TRACE` 指向一个文件时写盘；未设 ⇒ 第一行即返回，
    /// **程序集行为逐字不变**（零 I/O 红线）。设了以后每个需求写若干行：
    ///   `P2_FLOOR|&lt;需求键&gt;|&lt;下界&gt;|childUnavailable=…`   Phase2 算出的下界（含连续份额修正后）
    ///   `P2_DONE |&lt;需求键&gt;|&lt;本需求最晚完工&gt;|tasks=…`      Phase2 登记给下游用的完工时间
    ///   `P4_FLOOR|&lt;需求键&gt;|&lt;下界&gt;|childUnavailable=…`   Phase4 修复时拿到的下界
    ///   `P4_DONE |&lt;需求键&gt;|&lt;修复批最晚完工&gt;|tasks=…`      Phase4 修复出来的完工时间
    /// 拿到这几个数就能判「下界是没算出来 / 算出来了但传丢了 / 传到了但被别的东西顶掉了」。
    /// 开关自身故障一律吞掉：调试代码不许影响求解。
    /// </summary>
    private static readonly string? FloorTracePath =
        Environment.GetEnvironmentVariable("APS_PHASE5_FLOOR_TRACE");

    /// <summary>
    /// 逐需求合批/完工登记轨迹（`APS_P2_DEMAND_DUMP=&lt;path&gt;`，未设 ⇒ null、零开销）。
    /// 列：<c>key / newTasks数 / NewTasks最晚完工 / MergedTargets / 写入前字典值 / 标志</c>；
    /// 标志 <c>WOULD_SHRINK</c> = 本次赋值会把 ApplyMergedTargets 刚写的更晚值改小（记账失效嫌疑）。
    /// 纯观测：写不出去一律吞掉，绝不干扰求解。
    /// </summary>
    private static readonly string? DemandDumpPath =
        Environment.GetEnvironmentVariable("APS_P2_DEMAND_DUMP");

    internal static void TraceCrossMaterialFloor(
        string tag,
        string demandKey,
        DateTime value,
        string extra = "")
    {
        var path = FloorTracePath;
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            System.IO.File.AppendAllText(
                path,
                string.Concat(
                    tag, "|", demandKey, "|",
                    value.ToString("yyyy-MM-dd HH:mm:ss.fffffff"),
                    "|", extra, Environment.NewLine));
        }
        catch
        {
            // 调试开关自身故障不得影响求解
        }
    }

    /// <summary>
    /// 登记「本需求已落定的最早 Task 起点」（只取更早者）。2026-10-28：合批守卫的判据来源 ——
    /// 已发布的需求起点不会再回头改，故合批延长目标 Task 的 End 时必须先跟它比。
    /// </summary>
    private static void RegisterDemandEarliestStart(
        ConstraintContext constraints, string demandKey, DateTime earliestStart)
    {
        if (constraints.DemandEarliestStart.TryGetValue(demandKey, out var existing))
        {
            if (earliestStart < existing)
            {
                constraints.DemandEarliestStart[demandKey] = earliestStart;
            }
            return;
        }

        constraints.DemandEarliestStart[demandKey] = earliestStart;
    }

    private static DateTime MinOf(DateTime a, DateTime b) => a <= b ? a : b;

    /// <summary>
    /// 2026-10-28：把「本次落定里被合批延长过的目标」按**延长后**的 End 回写 `demandCompletion`，
    /// 并按延长后的起点登记 `DemandEarliestStart`；返回这些目标里最晚的 End
    /// （= 发起合批/参与合批的那个需求自己的真实完成时间，它可能一整批都没有新 Task）。
    /// </summary>
    private static DateTime? ApplyMergedTargets(
        ConstraintContext constraints,
        Dictionary<string, DateTime> demandCompletion,
        IReadOnlyList<(string DemandKey, DateTime Start, DateTime End)> mergedTargets)
    {
        DateTime? latestEnd = null;
        foreach (var target in mergedTargets)
        {
            if (string.IsNullOrEmpty(target.DemandKey))
            {
                continue;
            }

            if (!demandCompletion.TryGetValue(target.DemandKey, out var current)
                || target.End > current)
            {
                demandCompletion[target.DemandKey] = target.End;
            }

            RegisterDemandEarliestStart(constraints, target.DemandKey, target.Start);

            if (latestEnd is null || target.End > latestEnd.Value)
            {
                latestEnd = target.End;
            }
        }

        return latestEnd;
    }

    /// <summary>
    /// 块4（任务喂任务，方案A）：计算某需求的「子件完成时间」动态物料下界。
    /// 取该需求所有直接子件（CrossMaterialParentToChildren）已排程完成时间的最大值。
    /// 若任一子件尚未成功排程（缺料），返回 childUnavailable=true，调用方应标记父件 Unscheduled。
    /// 无子件时返回 DateTime.MinValue（无动态下界，等价于旧行为）。
    /// </summary>
    /// <summary>
    /// 2026-11-04｜**预计算「纯提前期」预计完成时间**（0号位 回执 §一／§二／§五）。
    ///
    /// 【做什么】用 `StageTimingNodeBuilder.Build(request, constraints, 空任务集)` 算一遍，
    ///   只取「**无末端 Task** 且 **`StageTimings` 非空**」的条目 —— 这正好是
    ///   `StageTimingNodeBuilder` 注释里的 (ii) 支：**纯无 Routing 的合法时间约束**。
    ///   有 Routing 却没有末端 Task 的 (iii) 支 `StageTimings` 为空 ⇒ 自动排除，
    ///   **不会**把「占位/候选诊断时间」当合法时间给父件用。
    ///
    /// 【为什么在 Phase2 之前算】父件取子件时间只认 `demandCompletion`（真产出 Task 才有条目），
    ///   而 StageTiming 要到 Phase5 才生成 ⇒ 时间链断开、父件必然连坐。本方法把它提前备好。
    ///
    /// 【为什么不自己累加 LT】0号位 回执 §一 逐字：「**不指定必须使用某个内部字典或简单累加LT的技术实现**」
    ///   ⇒ 复用既有实现，保证与 Phase5 输出的完成时间**同一算法、同一个值**，不产生第二套真相。
    ///
    /// 【语义边界】该时间属**计划层预计物料可用时间**，不代表实物已生产/报工/入库；
    ///   本方法只产出**时间**，不触碰库存、PI 可承接数量、MES 开工或领料资格。
    /// </summary>
    /// <remarks>
    /// 2026-11-21：`private` → **`internal`**，仅供 `LPS.APS.Tests` 直测（与同文件其它为测试开放的方法同口径）。
    /// 生产调用链不变；测试要验两件事：①能算出时间片；②**TraceNotes 回滚**生效（不重复注入 Issue）。
    /// </remarks>
    internal static Dictionary<string, LeadTimeOnlyAvailability> BuildLeadTimeOnlyCompletion(
        DomainSolveRequest request,
        ConstraintContext constraints)
    {
        var map = new Dictionary<string, LeadTimeOnlyAvailability>(StringComparer.Ordinal);

        // 2026-12-02（0号位 v2.8 §3 Q11）：**带数量**的可信可用事件。
        //   · `CertainQty` = 该需求本条事实的**可信数量**（时间已证 ⇒ 全额；未证 ⇒ 0）；
        //   · 父件按「逐边必要量」比较，不足即不假齐套（`GetDynamicMaterialFloor` 的数量闸，默认关闭）。
        // ── 2026-12-02（v2.11 §4 Q11「投入≠净产出」）：确定可用量取**净产出** `NetOutputQty`，
        //   不得用 `PlannedProcessQty`（投入）顶替。净产出缺失/为负 ⇒ 0（父件 fail-closed），
        //   绝不把投入量当可供给量。
        var demandQty = request.LogicalProductionDemands
            .Where(d => !string.IsNullOrEmpty(d.LogicalDemandKey))
            .GroupBy(d => d.LogicalDemandKey, StringComparer.Ordinal)
            .ToDictionary(
                g => g.Key,
                g => g.First().NetOutputQty > 0m ? g.First().NetOutputQty : 0m,
                StringComparer.Ordinal);

        // ── 2026-12-02（v2.11 §4 Q11「true 但无供给资格」）：时间可信 ≠ 供给承诺（S-008）。
        //   · 无 `AllocationLineage` ⇒ 合法独立需求，按自身净产出；
        //   · 有分配行但**全部** `SupplyType` 为空 ⇒ 供给身份未证，**不入确定通道**（不猜、不按整量顶替）。
        var lineageByDemand = (request.AllocationLineage ?? Array.Empty<AllocationLineage>())
            .Where(l => !string.IsNullOrEmpty(l.DemandKey))
            .GroupBy(l => l.DemandKey, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        bool SupplyQualified(string demandKey)
            => !lineageByDemand.TryGetValue(demandKey, out var rows)
               || rows.Any(r => !string.IsNullOrWhiteSpace(r.SupplyType));

        // ⚠ `Build` 内部会往 `constraints.TraceNotes` **追加** `STAGE_LEADTIME_MISSING` /
        //   `DEMAND_COMPLETION_TIME_UNAVAILABLE` 等注记。本处是「提前预演」，
        //   正式的那份由 Phase5 再产一次 ⇒ 必须**回滚**，否则同一 Stage 会出两条相同 Issue
        //   （实测：不回滚直接打红 5 条既有单测）。与 Phase2 试排的 watermark 口径一致。
        var traceWatermark = constraints.TraceNotes.Count;
        // §4.4：有阈值但阈值段完成时间未知的需求（不入 map，父件 fail-closed；下面统一留痕）。
        var thresholdCompletionUnknown = new List<(string DemandKey, string RequiredStageCode)>();
        // 时间可信但供给资格未证的需求（v2.11 §4）：不入确定通道，显式留痕。
        var supplyIdentityUnknown = new List<string>();
        int withTimings = 0, emptyTimings = 0, factCount = 0, uncertainTimings = 0;
        try
        {
            var facts = StageTimingNodeBuilder.Build(request, constraints, Array.Empty<FinalTaskDraft>());
            factCount = facts.Count;
            foreach (var fact in facts)
            {
                // ── 2026-12-02（0号位 执行函 v2.7 §4，S-008 硬纠偏）：**只收 `CompletionTimeCertain == true`** ──
                //   冻结逐字（有效规则 v1.14 S-008 / 06 v1.43 §结果层）：
                //     「时间可信不等于供给承诺；`CompletionTimeCertain` **false/null 不可作确定下游可用**，
                //       true 仍须原供给资格。」
                //   ⇒ 本表是**父件排程下界**（确定可用通道），只能收 `true`；
                //     false/null 一律**不入确定通道**，父件按既有 `childUnavailable` fail-closed
                //     （原未闭合/技术异常/业务未排治理），**不得**因过滤而让父件提前排。
                //   ⚠ 0号位 明确：不采纳「false 无条件作正常父件硬下界」，也不采纳「过滤后允许父件提前排」；
                //     亦**不得**用 `APS_P2_STAGETIMING_FLOOR=0` 关闭真实硬约束来规避本项。
                //   ⚠ **只过滤「入下界」**，不影响诊断：阈值段未知仍照常登记 `STAGE_THRESHOLD_COMPLETION_UNKNOWN`。
                var certain = fact.CompletionTimeCertain == true;

                if (fact.TerminalFinalDraftId is null
                    && fact.StageTimings is { Count: > 0 })
                {
                    // ── 2026-11-24（0号位《逐DemandStage链…》§二.3）──
                    //   逐字：「下游如依赖该 Stage，最早开始时间不得早于上游**最后必要数量**的
                    //   合法阶段完成时间/所需 LT」。
                    //   `RequiredStageCode` = BOM 边的供给阈值 Stage（子件做到这个 Stage 即可被父件使用）；
                    //   ⇒ 有阈值时必须取 **`RequiredStageCompletionTime`**（该阈值段的完成时点），
                    //     而不是整链 `CompletionTime` —— 后者含阈值之后的工序，会把父件**不必要地推后**，
                    //     违反「既不提前释放不合格供给、也不错误压到末端完工时点」（0号位 2026-10-23 §3 R09-T11）。
                    //   无阈值（`RequiredStageCode` 空）⇒ 冻结口径是「全工艺完成才可供给」⇒ 用整链完成时间。
                    // ── 2026-11-25（0号位 v1.3 §4.4）：**缺阈值不得假回落** ──
                    //   逐字：「要求逐边阈值、真实最后必要数量、实际可信时间、合法绑定和供给类型，
                    //   **缺阈值不能假回落**；如果阈值合法且后段无关不应过阻」。
                    //   ⇒ 分三种情形，**不再一律 `?? CompletionTime`**：
                    //     ① 无阈值（`RequiredStageCode` 空）⇒ 冻结口径「全工艺完成才可供给」⇒ 整链完成时间（合法）；
                    //     ② 有阈值且阈值段完成时间**已知** ⇒ 用该时间（不把后段无关工序算进来）；
                    //     ③ 有阈值但阈值段完成时间**未知**（如缺 LT/缺窗/链上无该 Stage）⇒
                    //        **不入 map**：父件走既有 `childUnavailable` fail-closed，并留痕；
                    //        不得拿整链完成时间顶替（那会把父件过度推后，且掩盖真实缺口）。
                    var hasThreshold = !string.IsNullOrWhiteSpace(fact.RequiredStageCode);
                    var factQty = demandQty.TryGetValue(fact.LogicalDemandKey, out var q) ? q : 0m;
                    var supplyQualified = SupplyQualified(fact.LogicalDemandKey);
                    if (!hasThreshold)
                    {
                        if (certain && supplyQualified)
                        {
                            map[fact.LogicalDemandKey] = new LeadTimeOnlyAvailability
                            {
                                CompletionTime = fact.CompletionTime,
                                CertainQty = factQty
                            };
                            withTimings++;
                        }
                        else if (certain)
                        {
                            // S-008：时间可信但供给资格未证 ⇒ 不入确定通道（不猜）。
                            supplyIdentityUnknown.Add(fact.LogicalDemandKey);
                        }
                        else
                        {
                            // S-008：时间不可信 ⇒ 不入确定下界（父件 fail-closed），但不删除依赖、不提前排。
                            uncertainTimings++;
                        }
                    }
                    else if (fact.RequiredStageCompletionTime is DateTime thresholdEnd)
                    {
                        if (certain && supplyQualified)
                        {
                            map[fact.LogicalDemandKey] = new LeadTimeOnlyAvailability
                            {
                                CompletionTime = thresholdEnd,
                                CertainQty = factQty
                            };
                            withTimings++;
                        }
                        else if (certain)
                        {
                            supplyIdentityUnknown.Add(fact.LogicalDemandKey);
                        }
                        else
                        {
                            uncertainTimings++;
                        }
                    }
                    else
                    {
                        thresholdCompletionUnknown?.Add(
                            (fact.LogicalDemandKey, fact.RequiredStageCode!));
                    }
                }
                else
                {
                    emptyTimings++;
                }
            }
        }
        finally
        {
            if (constraints.TraceNotes.Count > traceWatermark)
            {
                constraints.TraceNotes.RemoveRange(
                    traceWatermark, constraints.TraceNotes.Count - traceWatermark);
            }
        }

        // ── 2026-11-25（0号位 v1.3 §4.4）：有阈值但阈值段完成时间未知 ⇒ **显式留痕**（不静默） ──
        //   这些需求**没有**进入下界 map ⇒ 父件按既有 `childUnavailable` fail-closed，
        //   不会因为「拿整链完成时间顶替」而被过度推后，也不会被当成已齐料。
        foreach (var (demandKey, requiredStage) in thresholdCompletionUnknown)
        {
            constraints.TraceNotes.Add(new SolveTraceNote
            {
                Key = demandKey,
                ReasonCode = "STAGE_THRESHOLD_COMPLETION_UNKNOWN",
                Level = "Warning",
                Message = $"该需求有供给阈值 Stage `{requiredStage}`（`RequiredStageCode`），"
                          + "但其阈值段完成时间取不到（缺 LT / 缺合法 WORK 窗 / 链上无该 Stage）"
                          + "⇒ **不把它当作可用下界**：父件按缺料 fail-closed，"
                          + "**不拿整链完成时间顶替**（不假回落）。待事实补齐后重算。",
            });
        }

        // ── 2026-12-02（v2.11 §4 Q11）：时间可信但**供给资格未证** ⇒ 显式留痕（不静默）──
        //   这些需求**没有**进入确定下界 map ⇒ 父件按既有 `childUnavailable` fail-closed，
        //   不会因为「时间 true」就被当成可供給（S-008：true 仍须原供给资格）。
        foreach (var demandKey in supplyIdentityUnknown.Distinct(StringComparer.Ordinal))
        {
            constraints.TraceNotes.Add(new SolveTraceNote
            {
                Key = demandKey,
                ReasonCode = "LT_SUPPLY_IDENTITY_UNKNOWN",
                Level = "Warning",
                Message = "该需求阶段时间可信（CompletionTimeCertain=true），但其分配行 `SupplyType` 全为空 "
                          + "⇒ 供给资格未证，**不入确定可用下界**；父件按缺料 fail-closed，"
                          + "不得以时间可信顶替供给承诺。",
            });
        }

        // 2026-11-04（纯观测）：分因计数 —— 回答「无工艺子件为什么没算出 StageTiming」。
        //   `noChain` = 需求压根没进 `BuildCore`（多半连 BOM/Stage 链都没有 ⇒ 无从累加 LT）；
        //   `emptyTimings` = 进了但没有时间片（缺 LT 或没有合法 WORK 窗口）；
        //   `withTimings` = 真正可用于父件下界的条目数。
        //   ⚠ **默认不发**：`TraceNotes` 是**对外载体**（2号位 原样落库），本条是内部探针；
        //     且既有单测按条数断言，无条件注入会打红（实测 2 条）。
        //     只在跑批工装下开门：`APS_STAGE_TIMING_PROBE=1`。
        if (Environment.GetEnvironmentVariable("APS_STAGE_TIMING_PROBE") == "1")
        {
            constraints.TraceNotes.Add(new SolveTraceNote
            {
                Key = "(lt-probe)",
                ReasonCode = "STAGE_TIMING_PROBE",
                Level = "Info",
                Message = $"纯提前期预计算：需求 {request.LogicalProductionDemands.Count} 条，"
                          + $"进 BuildCore {factCount} 条，"
                          + $"无 Stage 链/未产出 {request.LogicalProductionDemands.Count - factCount} 条；"
                          + $"有时间片 {withTimings} 条（可作父件下界），"
                          + $"时间片为空 {emptyTimings} 条（缺 LT 或无合法 WORK 窗口）；"
                          + $"**时间不可信（CompletionTimeCertain=false/null）{uncertainTimings} 条 —— 按 S-008 不入确定下界**。"
            });
        }

        return map;
    }

    /// <summary>
    /// 跨物料动态下界（时间 + 可选数量闸）。
    /// <para><b>可见性</b>：`internal` 仅为让 <c>LPS.APS.Tests</c> 能对数量闸逐条取证
    /// （v2.8 §3 Q11）；生产调用方只有本类 <c>Schedule</c> 一处。</para>
    /// </summary>
    internal DateTime GetDynamicMaterialFloor(
        string demandKey,
        ConstraintContext constraints,
        Dictionary<string, DateTime> demandCompletion,
        out bool childUnavailable,
        List<string>? missingChildren = null,
        IReadOnlyDictionary<string, LeadTimeOnlyAvailability>? leadTimeOnlyCompletion = null,
        IReadOnlyDictionary<string, decimal>? demandLandedNet = null,
        List<string>? missingByQuantity = null,
        decimal parentNetOutputQty = 0m,
        Dictionary<string, decimal>? childConsumedByParents = null)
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
            LeadTimeOnlyAvailability? ltEntry = null;
            if (!demandCompletion.TryGetValue(childKey, out var childEnd))
            {
                // ── 2026-11-04（0号位 回执 §一／§二）：**子件整条无 Routing 时的 StageTiming 预计完成时间** ──
                //   逐字：「APS是未来生产计划系统，不能以子件尚未实际生产完成作为拒绝父件未来排程的理由。
                //     对于合法无Routing Stage，按现行冻结规则形成的 StageTimingNode 预计完成时间，
                //     应参与后续 Stage 及父子件之间的计划时间约束计算。」
                //   该时间属**计划层预计物料可用时间**，不增加真实库存、不扩大 PI 可承接数量
                //     （见回执 §一 第 3 段）⇒ 本处只作**时间下界**，不改任何数量/库存/资格判定。
                //   ⚠ 仅对「无末端 Task 且有 StageTimings」的合法时间约束生效；有 Routing 却未排的需求
                //     不在该集合内（`StageTimingNodeBuilder` 已抑制其候选口径）⇒ 仍走下方连坐。
                if (leadTimeOnlyCompletion is not null
                    && leadTimeOnlyCompletion.TryGetValue(childKey, out var estimated))
                {
                    ltEntry = estimated;
                    childEnd = estimated.CompletionTime;
                }
                else
                {
                    // 子件未成功排程 → 父件缺料，硬约束无法满足
                    childUnavailable = true;
                    // 纯观测出口（2026-11-02）：调用方据此把「已失败／未轮到／悬空键」分出来，不参与判定
                    if (childKey != null) missingChildren?.Add(childKey);
                    continue;
                }
            }

            // ── 2026-12-02（0号位 v2.8 §3 Q11）：**数量闸**（默认关闭，受控开启）──
            //   逐字口径：「只有可信 + 供给资格 + 必要 Stage + 真实份额的数量进入确定可用事件；
            //   60 确定 + 40 未知：父需 60 可开工，父需 100 不得声称齐备。」
            //   · `availableCertain` = 已落定净量 + LT-only 可信量（两者不相加重复：LT-only 只在
            //     `demandCompletion` 无该子件时才取，见上分支）；
            //   · `required` = 本父件→该子件的逐边必要量（`CrossMaterialRequiredQty`）；
            //   · 多父：`childConsumedByParents` 累计已承诺量，**不重复消费**同一份可信量。
            //   ⚠ 关闭时这三个参数一行都不读 ⇒ 行为与改前逐字相同。
            if (constraints.EnforceCrossMaterialQuantityGate)
            {
                var availableCertain = ltEntry?.CertainQty ?? 0m;
                if (availableCertain <= 0m
                    && demandLandedNet is not null
                    && demandLandedNet.TryGetValue(childKey, out var landedQty))
                {
                    availableCertain = landedQty;
                }

                var required = constraints.CrossMaterialRequiredQty.TryGetValue((demandKey, childKey), out var rq)
                    ? rq
                    : 0m;

                if (required > 0m)
                {
                    var already = childConsumedByParents is not null
                                  && childConsumedByParents.TryGetValue(childKey, out var consumed)
                        ? consumed
                        : 0m;

                    if (availableCertain - already < required)
                    {
                        // 真实未满足量保留：不假齐套、不提前排父件
                        childUnavailable = true;
                        missingByQuantity?.Add(childKey);
                        continue;
                    }

                    if (childConsumedByParents is not null)
                    {
                        childConsumedByParents[childKey] = already + required;
                    }
                }
            }

            // P1-12：父件消费相对子件完工的滞后时间（分钟），累加到子件完成时间上。
            if (constraints.CrossMaterialLagMinutes.TryGetValue((demandKey, childKey), out var lagMinutes))
            {
                childEnd = childEnd.AddMinutes((double)lagMinutes);
            }

            if (childEnd > floor)
            {
                floor = childEnd;
            }
        }

        return floor;
    }

    /// <summary>
    /// 初始化资源占用追踪
    /// 文档：§四 4.8、§六 Phase 1
    /// 预填充 Execution/Firm/Frozen 锁定任务的资源占用
    /// P0-06修复：同时预填充Candidate外Domain ACTIVE共享资源阻挡块
    /// </summary>
    private Dictionary<int, List<TimeWindow>> InitializeResourceOccupancy(
        IReadOnlyList<ResourceDefinition> resources,
        ConstraintContext constraints)
    {
        var occupancy = new Dictionary<int, List<TimeWindow>>();
        foreach (var resource in resources)
        {
            occupancy[resource.ResourceId] = new List<TimeWindow>();
        }

        // 预填充锁定任务的资源占用
        foreach (var lockedTask in constraints.LockedTasks.Values)
        {
            if (occupancy.ContainsKey(lockedTask.ResourceId))
            {
                AddOccupancyWindow(occupancy, null, lockedTask.ResourceId,
                    new TimeWindow(lockedTask.LockedStart, lockedTask.LockedEnd));
            }
        }

        // P0-06修复：预填充外Domain ResourceBlock（Candidate外ACTIVE共享资源阻挡）
        foreach (var blockList in constraints.ResourceBlocks.Values)
        {
            foreach (var block in blockList)
            {
                if (occupancy.ContainsKey(block.ResourceId))
                {
                    AddOccupancyWindow(occupancy, null, block.ResourceId,
                        new TimeWindow(block.StartTime, block.EndTime));
                }
            }
        }

        return occupancy;
    }

    /// <summary>
    /// 获取从指定阶段/工序开始的工序列表（拓扑排序）
    /// 文档：§四 4.4 RoutingDependency，§七 Level 0硬约束
    /// PI Position 执行起点上下文专项：支持 Operation 粒度裁剪（StartOperationCode）
    /// P0-01修复：改为 internal static，供 Phase4 TryResourceSwitch 复用，
    /// 使 Phase4 与 Phase2 使用同一套 Kahn 拓扑排序 + StartOperationCode/StartStageCode 裁剪逻辑。
    /// </summary>
    internal static List<OperationNode> GetOperationsFromStage(
        string startStageCode,
        string? startOperationCode,
        RoutingGraph routingGraph,
        ConstraintContext constraints,
        out string? failureReason,
        string? requiredStageCode = null)
    {
        failureReason = null;

        // EX-T08（2026-11-20，1号位）：**按 `RequiredStageCode`（供给阈值 Stage）截断工序链**。
        //   冻结依据（`LogicalProductionDemand.RequiredStageCode` 字段说明，源自 PM《BOM取用…》§八）：
        //     「子件做到这个 Stage 以后，才成为当前父件可使用的 Supply。…
        //       **本需求不必走完该物料全部 Stage，做到本阶段即为终点**。」
        //   改前：本方法只裁「起点」、**完全没有终点裁剪** ⇒ 实测 `RequiredStageCode=STAGE2` 的 3 段工艺
        //     仍排到 STAGE3（越过供给阈值继续生产，白占产能）。
        //   口径：截断到**该 Stage 的最后一道工序**（该 Stage 内的多道工序仍要全部做完）；
        //     若该 Stage 不在本路径图中（数据不一致）⇒ **保持原链不截断**（不据此静默删工序）。
        List<OperationNode> CropToRequiredStage(List<OperationNode> ordered)
        {
            if (string.IsNullOrEmpty(requiredStageCode) || ordered.Count == 0) return ordered;
            var cutIndex = -1;
            for (var i = 0; i < ordered.Count; i++)
            {
                if (string.Equals(ordered[i].StageCode, requiredStageCode, StringComparison.Ordinal))
                    cutIndex = i;   // 取**最后一道**属于该 Stage 的工序
            }
            if (cutIndex < 0 || cutIndex >= ordered.Count - 1) return ordered;
            return ordered.Take(cutIndex + 1).ToList();
        }

        // 构建邻接表和入度表。节点身份 = (StageCode, OperationCode)（0号位 2026-09-29 裁决 §5.3）
        var adjacency = new Dictionary<OperationNodeKey, List<OperationNodeKey>>();
        var inDegree = new Dictionary<OperationNodeKey, int>();

        foreach (var nodeKey in routingGraph.Operations.Keys)
        {
            adjacency[nodeKey] = new List<OperationNodeKey>();
            inDegree[nodeKey] = 0;
        }

        // 根据 RoutingDependency 构建图。边的两端已是节点键（Phase1 已消解 Stage 归属），
        // 故不再有「按工序码对不上 ⇒ 静默漏接」的旧问题。
        foreach (var dep in routingGraph.Dependencies.Values.SelectMany(list => list))
        {
            if (adjacency.ContainsKey(dep.From) &&
                adjacency.ContainsKey(dep.To))
            {
                adjacency[dep.From].Add(dep.To);
                inDegree[dep.To]++;
            }
        }

        // Kahn 算法：拓扑排序
        var queue = new Queue<OperationNodeKey>();
        var result = new List<OperationNode>();

        // 将入度为0的工序加入队列
        foreach (var nodeKey in routingGraph.Operations.Keys)
        {
            if (inDegree[nodeKey] == 0)
            {
                queue.Enqueue(nodeKey);
            }
        }

        // BFS 拓扑排序
        while (queue.Count > 0)
        {
            var currentKey = queue.Dequeue();
            result.Add(routingGraph.Operations[currentKey]);

            // 减少后继工序的入度
            foreach (var successor in adjacency[currentKey])
            {
                inDegree[successor]--;
                if (inDegree[successor] == 0)
                {
                    queue.Enqueue(successor);
                }
            }
        }

        // P0-03修复：Routing有环时返回空列表，由调用方判定为技术失败
        if (result.Count < routingGraph.Operations.Count)
        {
            // Routing图存在环，属于输入数据结构非法
            // failureReason 保持 null，调用方据此判定为技术失败
            return new List<OperationNode>();
        }

        // PI Position 执行起点上下文专项：Operation 粒度裁剪优先
        // S24/S26：从 StartOperationCode 继续，裁掉已完成前序；非法时失败，不静默回退
        if (!string.IsNullOrEmpty(startOperationCode))
        {
            // ⚠ 同码跨 Stage（2号位 实测 117 物料）：起点须用 StartStageCode 消解，
            //   旧实现按工序码单键命中 ⇒ 任取一个 Stage 的同名工序，起点可能取错。
            var candidates = routingGraph.Operations.Keys
                .Where(k => string.Equals(k.OperationCode, startOperationCode, StringComparison.Ordinal))
                .ToList();

            if (candidates.Count == 0)
            {
                // S26：StartOperationCode 不存在于 Routing，输入/求解失败
                failureReason = $"StartOperationCode '{startOperationCode}' 不存在于 Routing";
                return new List<OperationNode>();
            }

            OperationNodeKey startKey;

            if (candidates.Count == 1)
            {
                startKey = candidates[0];

                // S26：StartOperationCode 与 StartStageCode 明显不一致
                var resolvedStage = routingGraph.Operations[startKey].StageCode;
                if (!string.IsNullOrEmpty(startStageCode) &&
                    !string.IsNullOrEmpty(resolvedStage) &&
                    !string.Equals(resolvedStage, startStageCode, StringComparison.Ordinal))
                {
                    failureReason = $"StartOperationCode '{startOperationCode}' 的 StageCode '{resolvedStage}' 与 StartStageCode '{startStageCode}' 不一致";
                    return new List<OperationNode>();
                }
            }
            else
            {
                var matched = candidates
                    .Where(k => string.Equals(k.StageCode, startStageCode, StringComparison.Ordinal))
                    .ToList();

                if (matched.Count != 1)
                {
                    // 起点自身歧义：不猜（0号位 §5.3 禁半升级 + 不静默原则）
                    failureReason = $"StartOperationCode '{startOperationCode}' 在 Routing 中对应多个 Stage"
                        + $"（{string.Join("/", candidates.Select(c => c.StageCode))}），无法唯一确定起点";
                    return new List<OperationNode>();
                }

                startKey = matched[0];
            }

            // 从该 Operation 开始，找所有可达后续工序（含自己）
            return CropToRequiredStage(CropToReachable(result, new[] { startKey }, routingGraph));
        }

        // P0-02修复 + 第4轮修复：根据StartStageCode裁剪已完成的Stage
        // 第4轮修复：StartStage不存在时不返回整条Routing，而是返回空（数据不一致）
        if (!string.IsNullOrEmpty(startStageCode))
        {
            var startOperations = result.Where(op => op.StageCode == startStageCode).ToList();

            if (startOperations.Count == 0)
            {
                // StartStageCode 在 Routing 中不存在，业务 Unscheduled（非技术失败）
                failureReason = $"StartStageCode '{startStageCode}' 不存在于 Routing";
                return new List<OperationNode>();
            }

            // 从 StartStage 工序开始，找所有可达后续工序（含自己）
            return CropToRequiredStage(
                CropToReachable(
                    result,
                    startOperations.Select(op => OperationNodeKey.Of(op.StageCode, op.OperationCode)),
                    routingGraph));
        }

        // 两者都空：返回完整 Routing（S23，从首工序开始）
        return CropToRequiredStage(result);
    }

    /// <summary>
    /// 从给定起点工序集合出发，裁剪拓扑序为"起点 + 所有可达后续工序"
    /// PI Position 执行起点上下文专项：Operation/Stage 粒度裁剪共用
    /// P0-01修复：改为 internal static，供 Phase4 TryResourceSwitch 复用。
    /// </summary>
    internal static List<OperationNode> CropToReachable(
        List<OperationNode> orderedOperations,
        IEnumerable<OperationNodeKey> startNodes,
        RoutingGraph routingGraph)
    {
        var reachableOps = new HashSet<OperationNodeKey>();
        var bfsQueue = new Queue<OperationNodeKey>();

        foreach (var startNode in startNodes)
        {
            if (reachableOps.Add(startNode))
            {
                bfsQueue.Enqueue(startNode);
            }
        }

        // BFS遍历：从Dependencies找每个工序的所有后续工序
        while (bfsQueue.Count > 0)
        {
            var currentOp = bfsQueue.Dequeue();

            // 遍历所有依赖边，找以currentOp为前驱的后续工序
            foreach (var kvp in routingGraph.Dependencies)
            {
                var toOp = kvp.Key;
                var edges = kvp.Value;

                // 如果存在从currentOp到toOp的边，且toOp未访问过
                if (edges.Any(e => e.From == currentOp) && !reachableOps.Contains(toOp))
                {
                    reachableOps.Add(toOp);
                    bfsQueue.Enqueue(toOp);
                }
            }
        }

        // 过滤：只保留可达的工序（节点身份须带 Stage 上下文，与图键同口径）
        return orderedOperations
            .Where(op => reachableOps.Contains(OperationNodeKey.Of(op.StageCode, op.OperationCode)))
            .ToList();
    }

    /// <summary>
    /// P1-02（StageOverlap）：取有效转运批量——优先路由 OperationNode.TransferBatchSize，缺省回落冻结 TransferBatchQty。
    /// </summary>
    private static decimal? GetEffectiveTransferBatch(OperationNode operation, StageOverlapParams stageOverlap)
    {
        if (operation.TransferBatchSize.HasValue && operation.TransferBatchSize.Value > 0)
            return operation.TransferBatchSize;
        if (stageOverlap.TransferBatchQty > 0)
            return stageOverlap.TransferBatchQty;
        return null;
    }

    /// <summary>
    /// P1-02（StageOverlap）：上游完成转运批量后下游即可提前开工；倒排时把上游结束时间向后延伸 overlapExtension。
    /// overlapExtension = 加工时长 × (1 - 转运批量/计划加工量)。AllowOverlap=false 或未配置批量时返回 Zero（严格串行）。
    /// </summary>
    private static TimeSpan GetOverlapExtension(OperationNode operation, decimal plannedProcessQty, TimeSpan processDuration, StageOverlapParams stageOverlap)
    {
        if (!stageOverlap.AllowOverlap)
            return TimeSpan.Zero;
        var transferBatch = GetEffectiveTransferBatch(operation, stageOverlap);
        if (transferBatch == null || transferBatch.Value <= 0 || transferBatch.Value >= plannedProcessQty)
            return TimeSpan.Zero;
        var ratio = transferBatch.Value / plannedProcessQty;
        return TimeSpan.FromMinutes(processDuration.TotalMinutes * (1 - (double)ratio));
    }

    /// <summary>
    /// Q11 预留提交比例（0 / 部分 / 全量）—— 只由「实际落定批」决定。
    /// **判定与采纳前预校验共用同一份**（0号位 v2.29 §2.3「先核完整写集」），不另写一遍。
    /// </summary>
    private static decimal ReservationScaleFor(
        LogicalProductionDemand demand,
        IReadOnlyList<ExecutionBatchDraft> batches,
        BatchPlanRunOutcome outcome)
    {
        if (!outcome.BatchFailed) return 1m;

        var hasMerge = outcome.MergedTargets is { Count: > 0 };
        if (outcome.NewTasks.Count == 0 && !hasMerge) return 0m;   // 零落定 ⇒ 整体撤销
        if (outcome.NewTasks.Count == 0 || demand.NetOutputQty <= 0m) return 1m;

        decimal landedQty = 0m;
        if (outcome.LandedBatchIndices is { } landedIndices)
        {
            foreach (var i in landedIndices)
            {
                if (i >= 0 && i < batches.Count) landedQty += batches[i].NetOutputQty;
            }
        }
        else
        {
            for (var i = 0; i < outcome.FailedBatchIndex && i < batches.Count; i++)
            {
                landedQty += batches[i].NetOutputQty;
            }
        }

        return Math.Clamp(landedQty / demand.NetOutputQty, 0m, 1m);
    }

    /// <summary>
    /// 共享供给预留的**明细同源校验**（0号位 v2.29 §2.3）：
    /// 每笔预留的数量必须等于其逐来源明细合计，否则**整份不提交**。
    /// 返回 <c>null</c> = 通过；否则为拒绝原因（调用方原样写进 TraceNote）。
    /// </summary>
    private static string? ValidateSharedCommitDetails(
        IReadOnlyDictionary<string, decimal> batchReservations,
        IReadOnlyDictionary<(string ChildKey, string SourceId), decimal> batchDetails,
        IReadOnlyDictionary<string, decimal> fallbackReservations,
        IReadOnlyDictionary<(string ChildKey, string SourceId), decimal> fallbackDetails,
        decimal reservationScale)
    {
        foreach (var reservation in batchReservations)
        {
            if (reservation.Value <= 0m) continue;

            var (count, sum) = DetailSumFor(batchDetails, reservation.Key);
            if (count == 0 || Math.Abs(sum - reservation.Value) > 0.0001m)
            {
                return $"逐批共享供给预留与来源明细不同源（子件 {reservation.Key}：预留 {reservation.Value}，明细合计 {sum}）";
            }
        }

        if (fallbackReservations.Count > 0 && reservationScale > 0m)
        {
            foreach (var reservation in fallbackReservations)
            {
                var alreadyPlanned = false;
                foreach (var planned in batchReservations)
                {
                    if (planned.Value > 0m
                        && string.Equals(planned.Key, reservation.Key, StringComparison.Ordinal))
                    {
                        alreadyPlanned = true;
                        break;
                    }
                }
                if (alreadyPlanned) continue;

                var take = reservation.Value * reservationScale;
                if (take <= 0m) continue;

                var (count, sum) = DetailSumFor(fallbackDetails, reservation.Key);
                if (count == 0 || Math.Abs(sum - reservation.Value) > 0.0001m)
                {
                    return $"共享供给预留与来源明细不同源（子件 {reservation.Key}：预留 {reservation.Value}，明细合计 {sum}）";
                }
            }
        }

        return null;
    }

    /// <summary>测试钩子：与生产**同一份实现**（不另写判据）。返回 null = 通过。</summary>
    internal static string? ValidateSharedCommitDetailsForTest(
        IReadOnlyDictionary<string, decimal> batchReservations,
        IReadOnlyDictionary<(string ChildKey, string SourceId), decimal> batchDetails,
        IReadOnlyDictionary<string, decimal> fallbackReservations,
        IReadOnlyDictionary<(string ChildKey, string SourceId), decimal> fallbackDetails,
        decimal reservationScale)
        => ValidateSharedCommitDetails(
            batchReservations, batchDetails, fallbackReservations, fallbackDetails, reservationScale);

    /// <summary>
    /// 单批预留与其逐来源明细是否**自洽**（0号位 v2.29 §2.3）。
    /// 每一笔正预留都必须有一份合计相等的明细；缺项或对不上 ⇒ <c>false</c>（本批不得落定）。
    /// </summary>
    private static bool SharedSupplyReservationDetailsConsistent(
        IReadOnlyDictionary<string, decimal> reservations,
        IReadOnlyDictionary<(string ChildKey, string SourceId), decimal> details,
        out string refusal)
    {
        refusal = string.Empty;
        foreach (var kv in reservations)
        {
            if (kv.Value <= 0m) continue;

            var (count, sum) = DetailSumFor(details, kv.Key);
            if (count == 0 || Math.Abs(sum - kv.Value) > 0.0001m)
            {
                refusal = $"子件 {kv.Key}：预留 {kv.Value}，明细合计 {sum}";
                return false;
            }
        }

        return true;
    }

    /// <summary>测试钩子：与生产**同一份实现**。</summary>
    internal static bool SharedSupplyReservationDetailsConsistentForTest(
        IReadOnlyDictionary<string, decimal> reservations,
        IReadOnlyDictionary<(string ChildKey, string SourceId), decimal> details,
        out string refusal)
        => SharedSupplyReservationDetailsConsistent(reservations, details, out refusal);

    private static (int Count, decimal Sum) DetailSumFor(
        IReadOnlyDictionary<(string ChildKey, string SourceId), decimal> details,
        string childKey)
    {
        var count = 0;
        var sum = 0m;
        foreach (var kv in details)
        {
            if (kv.Value <= 0m) continue;
            if (!string.Equals(kv.Key.ChildKey, childKey, StringComparison.Ordinal)) continue;
            sum += kv.Value;
            count++;
        }
        return (count, sum);
    }

    /// <summary>
    /// P1-01：一个候选**批方案**在给定工作缓冲上的试跑/落定结果。
    ///   · <c>BatchFailed</c>：任一批落不下（与既有 `batchFailed` 同口径）；
    ///   · <c>NewTasks</c>：本方案新产出的 Task（Merge 落定的批不产新 Task）；
    ///   · <c>SetupTotal</c> / <c>Completion</c>：供四层目标第 ④/③ 层比较。
    /// </summary>
    private readonly record struct BatchPlanRunOutcome(
        bool BatchFailed,
        List<FinalTaskDraft> NewTasks,
        decimal SetupTotal,
        DateTime Completion,
        int FailedBatchIndex,   // P0-03：首个**未落定**批在 batches 中的下标（-1 = 全部落定）
        string Direction,       // P1-01：本批方案**实际落定**所用方向（= 胜出候选自己的方向；无批落定 ⇒ 传入的原值）
        IReadOnlyDictionary<string, string> BatchDirections,   // NEW-P1-01：**批键 → 该批自身落定方向**（逐批独立）
        // ── 2026-10-28（PV190 硬校验失败真因之一）：合批落定的**目标需求 + 目标 Task 起止** ──
        //   合批把**别人既有 Task** 的 End 推后（PV190: 13:38:38 → 13:42:23），两边的登记都失真：
        //     ① 目标需求（Task 的 SourceDraftId）登记在自己铺完 Task 的那一刻，合批改写它时**没人回写**；
        //     ② 发起合批的需求整批无新 Task ⇒ 旧实现连条目都不登记（父件被当「缺料」）。
        //   本表 = 本次落定里所有「被延长过的目标」，外层据此把两者的完工时间都按**延长后**的值改写。
        //   空表 = 本次没有合批落定（与旧口径逐字等价）。
        IReadOnlyList<(string DemandKey, DateTime Start, DateTime End)> MergedTargets,
        // ── 2026-11-20（本号位，0号位「排不下红线」口径下的信息闭环）：**首个未落定批**试过的候选路径 ──
        //   只有**胜出**批才会登记 `ChosenBatchRoutePaths`（见 `RunBatchPlan` 步骤 4），失败批**一条都不登记**
        //   ⇒ 多路径物料 + 需求无固定 Route/Path 时，Phase4 `TryGetBatchRoutingGraph`「多路径且未登记不猜」
        //   ⇒ 修复连工艺图都取不到，永远 0 Task（实测：999561_135704/165555/185584 三条隔离样本同一形态）。
        //   本字段 = **Phase2 自己已经评过的**那一组候选路径（按候选下标顺序），供 Phase4 **按同一顺序重试**，
        //   不是重选路径、不引入任何新的猜测：候选集合与顺序完全来自 Phase2 的试排记录。
        //   null/空 = 批在候选循环之前就被否（或单候选已登记）⇒ 调用方按既有口径处理（零回归）。
        IReadOnlyList<RoutePathKey>? FailedBatchAttemptedPaths = null,
        // ── 0号位 v2.22 §2.3：**实际**失败/落定批集合（下标） ──
        //   旧调用方按 `FailedBatchIndex..end` 推断「其后各批未试」，一旦允许独立后批继续尝试，
        //   该推断会把已落定批误当未落定。这里显式记录真实集合；null = 旧口径（保持兼容）。
        IReadOnlyList<int>? FailedBatchIndices = null,
        IReadOnlyList<int>? LandedBatchIndices = null,
        IReadOnlyDictionary<string, IReadOnlyList<RoutePathKey>>? FailedBatchAttemptedPathsByBatch = null);

    /// <summary>
    /// 2026-10-20 性能：**单个 Routing 候选试排后的完整隔离状态**。
    ///
    /// 【为什么需要】落定（`RunBatchPlan` 步骤 4）原先是「在真实上下文上把胜出候选**重跑一遍**」。
    ///   但步骤 2 的试排本来就是在**真实上下文的等价快照**上跑的（`ProductTimeline.Clone()` /
    ///   `CloneOccupancy` / 任务表副本），且 `ScheduleDemandOperations` 是确定性的 —— 代码本身
    ///   一直依赖这一点（旧注释：「排程确定性 ⇒ 与试排同结果」）。既然如此，重跑一遍纯属白做：
    ///   实测占 ΣPhase 的 **29.7%**（16k 档 68,481 ms / 3,739 次，仅外层调用点）。
    ///
    /// 【本类做什么】把试排那次运行**留在手里的状态**按候选留存，胜者直接采纳：
    ///   占用表 / 任务表 / 份额表 / 产品时间线 / 新产 Task / 本次 trace 增量。
    ///
    /// 【语义为什么不变】
    ///   · 试排与落定的**唯一**差别原本就只有「对象身份不同、内容相同」（克隆 vs 真表）；
    ///     采纳 = 把内容完全相同的那份换回真表 ⇒ 后续 Phase 看到的状态逐字一致。
    ///   · `WroteTaskTables == false`（Merge 结构上不可能）时，试排的 `Tasks`/`Shares`
    ///     是**真表别名**且全程零写入（`ScheduleDemandOperations` 根本不接收 `scheduledTasks`）
    ///     ⇒ 采纳时无需、也不得清表重填。
    ///   · `Produced` 仍是原返回值 ⇒ 调用方 `scheduledTasks.AddRange(batchTasks)` / `newTasks`
    ///     的口径完全不变（Merge 成功时它是空表，与旧行为一致）。
    /// </summary>
    /// <summary>
    /// 2026-10-27 三十五刀：试排占用表的**共享工作副本**。
    ///   它就是一张普通的 <see cref="Dictionary{TKey,TValue}"/>（下游签名一个字都不用改），
    ///   额外只做一件事：**记录本次试排真正做过 COW 的资源键**（`Touched`）。
    ///   有了这份记录，候选跑完就能只还原那几条键（O(k)），而不用整表重拷（O(21,865)）。
    ///   ⚠ 记载点唯一：<see cref="EnsureOwnedCore"/> 真正深拷成功的那一处 —— 那里正是「该键的列表
    ///     从此不再与源表同引用」的唯一时刻。其余写入都是在已独占的列表上原地改，不产生新的键。
    /// </summary>
    private sealed class TrialOccupancy : Dictionary<int, List<TimeWindow>>
    {
        public TrialOccupancy(Dictionary<int, List<TimeWindow>> source) : base(source) { }

        /// <summary>本次试排中做过 COW 深拷的资源键（去重：每个键只会被记一次）。</summary>
        public List<int> Touched { get; } = new();

        public void NoteTouched(int resourceId) => Touched.Add(resourceId);
    }

    private sealed class RoutingTrialState
    {

        /// <summary>本候选是否可排（对应 `trials` 元组的 Feasible）。</summary>
        public bool Feasible;

        /// <summary>本候选的完成时间（供 <see cref="SelectBestRoutingCandidate"/>）。</summary>
        public DateTime Completion;

        /// <summary>本候选的 Setup 总量（供 <see cref="SelectBestRoutingCandidate"/>）。</summary>
        public decimal SetupMinutes;

        /// <summary>本候选**自己**的方向（试排/落定同向，P1-01）。</summary>
        public string Direction = string.Empty;

        /// <summary>
        /// 试排后资源占用的**增量**：{ 本候选 COW 脱钩过的资源键 → 试排后它的窗表 }。
        /// `PhaseTwoInitialScheduler.RunBatchPlan` 的候选循环走「共享表种子一次 + O(k) 还原」
        /// （2026-10-27 三十五刀）⇒ 未被 COW 的键与源表始终同一引用、内容未变，故不在此表里。
        /// ⚠ 采纳时**只逐条回灌本表**，不得再对其余键做 `Clear()`。
        /// </summary>
        public Dictionary<int, List<TimeWindow>> Occupancy = null!;

        /// <summary>
        /// 试排后的任务表。`WroteTaskTables == true` ⇒ **独立副本**（可直接回填真表）；
        /// `false` ⇒ **真表别名**（试排全程未写，采纳时不得清表）。
        /// </summary>
        public List<FinalTaskDraft> Tasks = null!;

        /// <summary>试排后的份额表（同 <see cref="Tasks"/> 的别名/副本口径）。</summary>
        public Dictionary<string, List<(string DemandKey, decimal ShareQty)>> Shares = null!;

        /// <summary>试排后的产品时间线（隔离克隆）。</summary>
        public ResourceProductTimeline Timeline = null!;

        /// <summary>本候选的试排是否**可能写**任务表/份额表（= `mergeStructurallyPossible`）。</summary>
        public bool WroteTaskTables;

        /// <summary>`RunDemandSchedule` 的原始返回值（Merge 成功时为空表，与旧落定同口径）。</summary>
        public List<FinalTaskDraft> Produced = null!;

        /// <summary>
        /// 2026-10-28：本候选**真的发生了合批**时，上报的「被合并后的目标 Task」（否则 null）。
        /// 落定后外层要拿它的起止时间回写 `demandCompletion` / `DemandEarliestStart` ——
        /// 合批把既有 Task 的 End 往后延了，父件的地板必须按**延长后**的值算。
        /// </summary>
        public FinalTaskDraft? MergedTask;

        /// <summary>本候选试排产生的 trace 增量（按水位切片；胜者采纳时补回真表）。</summary>
        public List<SolveTraceNote> Notes = null!;
    }

    /// <summary>
    /// P1-01：在**给定工作缓冲**上执行一个**批方案**（原 Phase2 批循环主体，逐字抽出）。
    ///
    /// 抽出目的：让「候选批方案试跑」与「最终落定」共用同一段逻辑 —— 试跑传克隆缓冲
    ///   （<paramref name="resourceOccupancy"/> / <paramref name="scheduledTasks"/> /
    ///    <paramref name="allocationTaskShare"/> / <paramref name="chosenBatchRoutePaths"/> /
    ///    <paramref name="chosenRoutePaths"/> 均为克隆），落定传真实对象。
    /// ⚠ `constraints.ProductTimeline` 仍由**调用方**负责隔离与还原（试跑前后 clone/restore），
    ///   因为它不是参数而是 `ConstraintContext` 上的共享可变状态。
    ///
    /// 每批流程（与 P0-03/P0-04 落码逐字一致）：
    ///   步骤 1 多批时按本批数量克隆需求（单批用原实例，零回归）；
    ///   步骤 2 各候选路径试排（隔离 `ProductTimeline` / occupancy / tasks / shares，回滚 TraceNotes）；
    ///   步骤 3 <see cref="SelectBestRoutingCandidate"/> 本批择优（Q-1 四层目标）；
    ///   步骤 4 **采纳胜出候选的试排状态**落定 + 逐批登记选中路径（RT-002）。
    ///      （2026-10-20 性能：旧实现是「在真实上下文重跑一遍」，与试排必然等价、纯属白做 ⇒ 已改为直接采纳。）
    /// </summary>
    private BatchPlanRunOutcome RunBatchPlan(
        IReadOnlyList<ExecutionBatchDraft> batches,
        LogicalProductionDemand actualDemand,
        List<(RoutePathKey Key, RoutingGraph Graph, List<OperationNode> Ops)> plannedCandidates,
        string direction,
        ConstraintContext constraints,
        Dictionary<int, List<TimeWindow>> resourceOccupancy,
        List<FinalTaskDraft> scheduledTasks,
        Dictionary<string, List<(string DemandKey, decimal ShareQty)>> allocationTaskShare,
        Dictionary<string, LogicalProductionDemand> demandByKey,
        DomainSolveRequest request,
        DateTime dynamicMaterialFloor,
        StageOverlapParams stageOverlap,
        bool mergeAllowed,
        Dictionary<string, RoutePathKey> chosenBatchRoutePaths,
        Dictionary<string, RoutePathKey> chosenRoutePaths,
        Dictionary<int, List<TimeWindow>>? occupancyPristine = null,   // 2026-10-08 COW：本表为克隆时传入其冻结快照
        bool isTrial = false,   // 2026-10-20 二十八刀：`scheduledTasks` 是**试排副本**（候选擂台）还是权威真表
        IDictionary<string, decimal>? reservationSink = null,   // v2.21 §3.1-3：本方案逐批实际预留（仅落定调用方传入）
        IDictionary<(string ChildKey, string SourceId), decimal>? reservationDetailSink = null,   // v2.23 §2.1：同上，逐来源明细
        CancellationToken cancellationToken = default,   // 2026-10-26 第十二刀：取消令牌（透传给 `RunDemandSchedule` → 合批擂台锚点循环）
        IReadOnlyDictionary<int, string>? effectiveStartStageByCandidate = null)   // 2026-12-16 D1-a 第二步：逐候选「链首推进后的起点 Stage」；null/未命中 ⇒ 沿用原起点（零回归）
    {
        // 2026-10-19 性能定位：本方法总调用次数（两个调用点：`:846` 多批落定路径 + `:1641` 批方案候选试排）。
        SolverDiagnostics.CountRunBatchPlanInvocation();

        // 多批时 Merge 受**身份保持**判据约束（见循环内 P1-01）。
        var multiBatch = batches.Count > 1;

        // ── 2026-10-27 三十五刀：占用表「种子一次 + 逐候选还原」──
        //   【实测理由】PV190 10 分钟档：`CloneOccupancy` 140,338 次 × 331 µs = 46,427 ms（≈8% 全程），
        //     其中 **123,331 次出自本方法的候选循环**（:1808）。而整张表的键数恒为 21,865（= 资源数），
        //     单次 331 µs ÷ 21,865 = 15 ns/键 —— 纯拷贝本来只要 3 ns/键，多出来的是**每次新分配 610 KB**：
        //     超过 85 KB 即进 LOH（大对象堆），既贵又制造 GC 压力。
        //   【做法】本方法内只从 `resourceOccupancy` 种**一次**共享表，各候选在其上做 COW 写入；
        //     候选跑完，只把「本次真正被 COW 过的资源键」还原回源表的值（O(k)，k 通常几十），
        //     并把这几条键的现值留作该候选的**增量**。
        //   【为什么结果逐位相同】① 未被写入的键在共享表里始终与源表**同一引用**（COW 只换被写的键）；
        //     ② 还原后引用重新相等 ⇒ 下一候选的 COW 判定与「每次都新建一份拷贝」完全一致；
        //     ③ 采纳时把增量写回源表 = 旧写法「`Clear()` + 整表重灌」的结果（未在增量里的键本就未变）。
        //   ── 2026-10-27 四十三刀：**懒建** ──
        //     并行模式下每个候选自建一份（候选之间不得共用一张可写表）⇒ 本表用不上。
        //     改成「第一次走串行候选循环时才建」，全并行时省掉每批一次 340 µs 的整表拷贝。
        //     ⚠ 建的时刻看到的 `resourceOccupancy` 已含前面各批采纳结果（采纳在批循环内即时写回），
        //       故「晚建」与「入口建」内容逐位相同。
        TrialOccupancy? sharedOccupancy = null;

        var newTasks = new List<FinalTaskDraft>();
        var batchFailed = false;
        var failedBatchIndex = -1;
        // 0号位 v2.22 §2.3：记录**实际**失败/落定批下标，供外层按真实集合记账（不再假定
        //   「首个失败批之后全部未试」——独立后批允许继续尝试并通过）。
        var failedBatchIndices = new List<int>();
        var landedBatchIndices = new List<int>();
        var failedBatchAttemptedPathsByBatch =
            new Dictionary<string, IReadOnlyList<RoutePathKey>>(StringComparer.Ordinal);
        // v2.21 §3.1-3：本方案内**逐批**累计的共享供给预留（额度必须跨批累加，
        //   否则第二批会把第一批已吃掉的份额再算一遍）。
        var batchSupplyAccumulated = new Dictionary<string, decimal>(StringComparer.Ordinal);
        // 2026-12-16：本方案内**已落定批**的净量累计，供逐批必要量做累计差分（消除截断误差累积）。
        //   只在真实落定点递增（与 batchSupplyAccumulated 同两处），失败批不计入。
        var landedAttemptQty = 0m;
        // 0号位 v2.23 §2.1：与上面同源的**逐来源**明细（成功批才累计；落定调用方据此提交）。
        var batchSupplyAccumulatedDetails = new Dictionary<(string ChildKey, string SourceId), decimal>();
        var batchSupplyFallbackReported = new HashSet<string>(StringComparer.Ordinal);
        // P1-01：记录**实际落定**所用方向（逐批覆盖；无批落定 ⇒ 保持传入值）。
        var landedDirection = direction;

        // NEW-P1-01：**逐批**记录各自落定方向（批键 → 方向）。冻结模型是「每个执行批独立联合求解」
        //   ⇒ 同一需求的不同批可各自落定到不同方向；只有逐批留痕才能让 Phase5 按 Task 所归批消费。
        var batchDirections = new Dictionary<string, string>(StringComparer.Ordinal);
        decimal setupTotal = 0m;
        var planCompletion = DateTime.MinValue;
        // 2026-10-28：合批落定的目标（被延长过的既有 Task 所属需求 + 其起止）。未合批 ⇒ 空表。
        var mergedTargets = new List<(string DemandKey, DateTime Start, DateTime End)>();
        // 2026-11-20：首个未落定批**试过的候选路径**（按候选下标顺序；未失败 ⇒ null）。
        IReadOnlyList<RoutePathKey>? failedBatchAttemptedPaths = null;

        for (int batchIndex = 0; batchIndex < batches.Count; batchIndex++)
        {
            var batch = batches[batchIndex];

            // ── P1-01（0号位 2026-10-08《未命名的Markdown文件 (1)(1).md》§八）：Merge 门控**不得按批数整类禁用** ──
            //   旧形态 `mergeAllowed && !multiBatch` 把「本需求拆成多批」直接解释成「**永久禁止 Merge**」，
            //   使正式字段 `BatchPolicy.AllowMerge` 对 multiBatch 这一整类 C 桶排程**整体失效**。
            //   0号位 同时明令「**不得简单删 `!multiBatch`**」（Execution Batch 已成正式身份）⇒ 整改分两步：
            //     ① 入口解禁：`allowMergeForThisBatch = mergeAllowed`（不再看批数）；
            //     ② 身份把关下移到**目标侧**：`requireIdentityPreserving = multiBatch` ⇒ 合并目标必须是
            //        **尚未归属任何执行批**（`ExecutionBatchDraftKey == null`）的 Task，合并结果采用**本批键**
            //        （见 `TryMergeDemandIntoTask`）⇒ 本批身份不丢；目标已属别的执行批则拒绝
            //        （否则一个 Task 混两个批键，违反「同 Batch 共 Key、不同 Batch 必不同键」）。
            //   ⚠ 结构性限制（**如实登记，不声称达标**）：现有 `FinalTaskDraft.ExecutionBatchDraftKey` 为**单值**、
            //     `AllocationTaskShare` 与 Phase5 `mergeLineage` **均无批键** ⇒「一个 Task 承载两个 Execution Batch
            //     身份」在当前载体上**无法表达**。故多批需求合并**只可能落在未归批目标上**，而本求解器在正常装配
            //     路径下**所有生产 Task 均带批键** ⇒ multiBatch 合并当前**实际不发生**。
            //     本次落地的是「入口不再整类禁用」（§八 第一半），**不是**「multiBatch 合并已可用」；
            //     第二半需**载体升级**（多值批键，或 `AllocationTaskShare` 加批键）⇒ 载体归 2号位、语义归 0号位，
            //     已出件提请（不降目标：做不到直说，不以「替代路径也算达标」充数）。
            //   单批需求保持既有行为（零回归）。
            var requireIdentityPreserving = multiBatch;
            var allowMergeForThisBatch = mergeAllowed;
            // 单批：直接用原实例（零回归）；多批才克隆并覆写本批数量。
            // ── 0号位 v1.7 两类小数（2026-11-19）：**第二类单批也必须用本批执行净量** ──
            //   旧形态只在 `multiBatch` 时克隆 ⇒ `count==1` 直接沿用原始实例 ⇒ 14.754 仍是 14.754，
            //   第二类的「ceil 一次」被静默丢掉（N-02 必红）。现改为：**本批净量与需求净量不等**（即发生圆整）
            //   时同样克隆，让 Task.Quantity 取本批**整数执行量**；原始小数另存登记表，不丢。
            var batchQtyDiffers = batch.NetOutputQty != actualDemand.NetOutputQty;
            var batchDemand = (multiBatch || batchQtyDiffers)
                ? CloneDemandWithBatchQty(actualDemand, batch.NetOutputQty, batch.PlannedProcessQty)
                : actualDemand;

            // ── v2.21 §3.1-3：**逐批**按本批净量判断共享供给是否够 ──
            //   本方案内前几批已吃掉的份额（`batchSupplyAccumulated`）叠加到「已消费」视图；
            //   不够 ⇒ 本批失败并停止其后各批（§六：首失败批之后不再尝试），**前序已落定批保留**。
            //   这一条取代「需求级按全边剩余量一刀切阻断」，合法小批因此能落下来（U = 真实未排）。
            var batchFloor = dynamicMaterialFloor;
            var batchSupplyReservations = new Dictionary<string, decimal>(StringComparer.Ordinal);
            var batchSupplyStatus = TryApplySharedSupplyFloor(
                request,
                newTasks.Count > 0 ? scheduledTasks.Concat(newTasks).ToList() : scheduledTasks,
                actualDemand.LogicalDemandKey,
                constraints,
                batchSupplyReservations,
                batchSupplyFallbackReported,
                ref batchFloor,
                out var batchSupplyReservationDetails,
                attemptQty: batch.NetOutputQty,
                parentNetOutputQty: actualDemand.NetOutputQty,
                extraConsumedByChild: batchSupplyAccumulated,
                // 0号位 v2.24 §2.1-1：逐来源份额同样叠进只读视图，否则第二批起被迫回落旧前缀。
                extraConsumedBySource: batchSupplyAccumulatedDetails,
                // 2026-12-16：已落定批净量累计 ⇒ 本批必要量按累计差分算，总和不产生截断残差。
                attemptedQtyBefore: landedAttemptQty);
            if (batchSupplyStatus == SharedSupplyFloorStatus.SupplyUnreached)
            {
                constraints.TraceNotes.Add(new SolveTraceNote
                {
                    Key = actualDemand.LogicalDemandKey ?? string.Empty,
                    ReasonCode = Phase2BlockCodes.SharedSupplyUnreached,
                    Level = "Warning",
                    Message = $"批 `{batch.BatchDraftKey}`（净量 {batch.NetOutputQty}）在共享供给台账上不足 ⇒ 本批不落定；"
                              + "前序已落定批保留；仅当冻结业务顺序/连续性明确禁止跳批时才停止后批，否则独立后批继续尝试。"
                });
                batchFailed = true;
                if (failedBatchIndex < 0) failedBatchIndex = batchIndex;
                failedBatchIndices.Add(batchIndex);
                // v2.22 §2.3：共享供给不足**不自动证明**后批也不足 ⇒ 继续尝试后批（独立可排的批不得误拒）。
                continue;
            }

            // ── 0号位 v2.29 §2.3（2026-12-09）：**本批**共享供给明细必须先自洽，再落定 ──
            //   旧实现在**全部任务已写入之后**（提交点）才核明细；核不过时只能拒账，
            //   本批 Task / 占用 / 份额已经写进去了 —— 单候选（直跑）分支正是这个形态。
            //   现在提前到本批写入之前：明细缺项/合计对不上 ⇒ 本批**不落定**（与供给不足同出口），
            //   不写任务/占用/份额、不累计预留；前序已落定批保留、独立后批继续尝试。
            if (!SharedSupplyReservationDetailsConsistent(
                    batchSupplyReservations, batchSupplyReservationDetails, out var detailRefusal))
            {
                constraints.TraceNotes.Add(new SolveTraceNote
                {
                    Key = actualDemand.LogicalDemandKey ?? string.Empty,
                    ReasonCode = "K06_RESERVATION_DETAIL_MISMATCH",
                    Level = "Warning",
                    Message = $"批 `{batch.BatchDraftKey}` 共享供给预留与来源明细不同源（{detailRefusal}）"
                              + " ⇒ 本批不落定（一处不写）；未排量按真实 U 保留。"
                });
                batchFailed = true;
                if (failedBatchIndex < 0) failedBatchIndex = batchIndex;
                failedBatchIndices.Add(batchIndex);
                continue;
            }

            // 步骤 2：候选试排（每条候选在**同一初始上下文**上跑完整排程，互不污染）。
            //   单候选（V1 常态 / A/B 固定路径）⇒ 试排后在真实上下文重跑，结果与既有完全一致（零回归）。
            var realTimeline = constraints.ProductTimeline;
            // P1-01：试排元组带**本候选自己的方向**（`Direction`）—— 候选比较层据此按各自方向裁决，
            //   不再用一个由「任意第一 Path」外推的方向套所有候选。
            var trials = new List<(RoutePathKey Key, bool Feasible, DateTime Completion, decimal SetupMinutes, string Direction)>();
            // 2026-10-20 性能：候选试排的**完整隔离状态**按序留存（与 `trials` 逐项对齐）——
            //   胜者直接采纳，免去在真实上下文上重跑一遍（步骤 4 原实现，实测 29.7% ΣPhase）。
            var trialStates = new List<RoutingTrialState>(plannedCandidates.Count);

            // ── 2026-10-19 性能：批分组索引**本批只建一次** ──
            //   `FindMergeableStageBatches` 首段的「按 `ExecutionBatchDraftKey` 分组」只依赖 `scheduledTasks`；
            //   本批候选循环内 `scheduledTasks` **不被改写**（写全落在 `trialTasks`/`trialOccupancy`/`trialShares`），
            //   且每候选的 `trialTasks` 都是它的逐条拷贝（`:1401`）⇒ 分组结果逐候选**完全一致**。
            //   原实现每候选重建一次，实测占 ΣPhase 14.6%（resources=16 / FinalTask=11,124）。
            //   懒建：仅当本批「Merge 结构上可能发生」且候选为**多工序**（分组只在 `operations.Count > 1`
            //   时被 `FindMergeableStageBatches` 读取）才建 ⇒ 单工序/关 Merge 路径**零额外开销**。
            Dictionary<string, List<FinalTaskDraft>>? batchGroupsIndex = null;
            // ── 2026-10-20 十三刀：**撤销** `FinalDraftId → scheduledTasks 下标` 表 ──
            //   2026-10-19 引入它是为了把摘除段的「全表扫描」降为「O(|锚批|) 直接定位」。当时统计口径
            //   把**试排**的摘除也算进去了（84,110 次）。2026-10-19 晚些已让试排路径跳过列表摘除
            //   （`detachTaskList: false`），于是**真正消费**它的只剩落定路径。
            //   实测（`正式基准_规模扫描_热点定位`，resources=32 / FinalTask=22,296，2026-10-20）：
            //     · 建表 **17,774** 次（每批一次，22,296 条 `Dictionary<string,int>` 插入 ≈ 1.64 ms/次）
            //     · 真正消费 **3,080** 次（`ComputeDetachPositions` 调用数）
            //     ⇒ 建 6 倍于用，且「建表」比「扫一遍表」本身更贵（多一次插入 + 数组分配）。
            //   ⇒ 一律走 `ComputeDetachPositions` 的**全表扫描回落**（该分支自 2026-10-19 起就在，
            //     注释明写「`taskIndexById == null` ⇒ 逐字走原路径、零回归」）。
            //   净效果：PrepIndex 里那一半（≈14.8 s，ΣPhase 的 20.9%）整段消失；回落开销 ≈ 3,080 × 0.45 ms ≈ 1.4 s。

            // 试排隔离：`constraints.TraceNotes` 是**共享可变**状态（Setup 追踪三元组在此追加），
            // 试排会把它当真实产出写进去 ⇒ 多候选试排会留下 N 份重复 trace。
            // 记下水位，试排结束回滚；步骤 4 在真实上下文重跑会重新写恰好一份。
            var traceNotesWatermark = constraints.TraceNotes.Count;

            // ══════════════════════════════════════════════════════════════════
            // 2026-10-27 四十三刀：**候选并行**
            //   一条执行批的多个 Routing 候选彼此独立（隔离面逐条核证见 `CandidateParallelismEnabled`）
            //   ⇒ 放不同线程同时试排，结果按**候选下标**归位。
            //   串行路径一个字没改：同一个 `RunCandidate` 体，`parallelCandidates == false` 时仍走
            //   「共享占用表 + O(k) 还原」「原地写 `constraints`」那一套。
            // ══════════════════════════════════════════════════════════════════
            var candidateCount = plannedCandidates.Count;
            // 只有 1 个候选时并行没有收益、只剩调度开销 ⇒ 直接串行。
            var parallelCandidates = CandidateParallelismEnabled && candidateCount > 1;

            // `trials` / `trialStates` 必须与 `plannedCandidates` **逐项对齐**：
            //   `SelectBestRoutingCandidate` 返回的是下标、`plannedCandidates[winnerIndex]` 也按下标取
            //   ⇒ 并行完成次序不得影响序列，故先按下标落槽、跑完再按序 materialize。
            var trialSlots = new (RoutePathKey Key, bool Feasible, DateTime Completion, decimal SetupMinutes, string Direction)[candidateCount];
            var trialStateSlots = new RoutingTrialState[candidateCount];

            // 「Merge 结构上可能发生」是**本批不变量**（只依赖 `allowMergeForThisBatch` 与 `batchDemand` 的两个
            //   连续份额标志，三者在候选之间都不变）⇒ 提到候选循环外算一次，供上方预建与逐候选共用。
            //   ⚠ 判据表达式逐字未改（原在循环体首部），只是位置外提。
            var mergeStructurallyPossible = allowMergeForThisBatch
                                            && !batchDemand.IsContinuation
                                            && !batchDemand.NoSplitMerge;

            // 并行模式下批分组索引必须在**并行区之外**建好：`BuildBatchGroupsIndex` 会写
            //   `_batchGroupsReuse` / `_batchGroupsSnapshot` / `_batchGroupsOverlayTailRefs` 等共享缓存
            //   ⇒ 循环内 `??=` 会变成多线程同时重建。触发条件与串行逐字相同。
            if (parallelCandidates && mergeStructurallyPossible && plannedCandidates.Exists(p => p.Ops.Count > 1))
            {
                batchGroupsIndex = BuildBatchGroupsIndex(scheduledTasks, useCache: true, rebindOwner: !isTrial);
            }

            void RunCandidate(int candidateIndex)
            {
                var (pathKey, graph, ops) = plannedCandidates[candidateIndex];

                // 2026-10-27 四十三刀：并行模式给**本候选**一份试排上下文；串行模式直接用原对象（零回归）。
                //   克隆只浅拷「可写面」：`ProductTimeline` + `TraceNotes` 各自新建（见 `ShallowCloneForTrial`），
                //   其余字段全是只读字典/标量 ⇒ 共享引用即可。
                var trialConstraints = parallelCandidates ? constraints.ShallowCloneForTrial() : constraints;

                // 2026-10-20 十次定位：`BatchPlanTrial` 里除 `DemandSchedule` 外还有约 31.5 s 没名字，
                //   本槽量「试排前准备」（方向解析 + 四份隔离副本）。纯观测。
                long swPrep = SolverDiagnostics.HotspotStart();

                // 本候选试排前的 trace 水位：试排增量按此切片留存（见 `RoutingTrialState.Notes`）。
                //   并行模式：`TraceNotes` 是本候选自有的空表 ⇒ 水位恒 0，切片即全表。
                var notesBefore = trialConstraints.TraceNotes.Count;

                if (ops.Count == 0)
                {
                    SolverDiagnostics.HotspotEnd(swPrep, SolverDiagnostics.Hotspot.TrialPrep);
                    trialSlots[candidateIndex] = (pathKey, false, DateTime.MinValue, 0m, direction);
                    // 占位：保持 `trialStateSlots` 与 `trialSlots` 逐项对齐（该候选不可排，永不会被选为胜者）。
                    trialStateSlots[candidateIndex] = new RoutingTrialState();
                    return;
                }

                // ── P1-01 整改核心：**本候选**按其**自身工序**解析实际方向 ──
                //   非 AUTO ⇒ 原样（零回归）；AUTO ⇒ 本路径的 lead 决定本路径的 Slack 判据。
                //   同一 `candidateDirection` 同时用于**试排**（本 trial 的完成时间）与**落定**（步骤 4），
                //   保证「候选比较所用方向」与「真实落定所用方向」**同向**（复审 §五.4）。
                long swPrepDir = SolverDiagnostics.HotspotStart();
                var candidateDirection = ResolveDirectionForOps(
                    direction, batchDemand, ops, trialConstraints, request.PlanningStart, batchFloor);
                SolverDiagnostics.HotspotEnd(swPrepDir, SolverDiagnostics.Hotspot.PrepDirection);

                // 性能计数（§九「Routing 试跑次数」）：每个（执行批 × Routing 候选）⇒ 一次候选试排。
                SolverDiagnostics.CountRoutingTrial();

                long swTimeline2 = SolverDiagnostics.HotspotStart();
                trialConstraints.ProductTimeline = realTimeline.Clone();
                SolverDiagnostics.HotspotEnd(swTimeline2, SolverDiagnostics.Hotspot.TimelineClone);

                // ── 占用表隔离：串行 / 并行两种做法，**内容逐位相同** ──
                //   串行（三十五刀）：本方法内只种一张共享表，候选在其上 COW；候选跑完只还原被脱钩的那几条键（O(k)）。
                //   并行（四十三刀）：每个候选**自建一份** `new TrialOccupancy(resourceOccupancy)` ——
                //     候选之间绝不能共用一张可写 `Dictionary`（`EnsureOwnedCore` 会 `working[id] = 新列表`）。
                //     代价 = 每候选一次 340 µs 整表拷贝（PV190：169,475 次 ≈ 57.7 s CPU，摊在 6.8 路并行上 ≈ 8 s 墙钟）
                //     —— 换来的是「候选互不干扰」这条正确性底线；串行下这笔钱一文不值，故只在并行分支付。
                //   两分支的 COW 判据完全相同：`pristine` 都指向 `resourceOccupancy`，`EnsureOwnedCore`
                //     仍靠「值列表是否与源表同一引用」决定要不要深拷 ⇒ 内容与原实现逐位一致。
                TrialOccupancy trialOccupancy;
                if (parallelCandidates)
                {
                    trialOccupancy = new TrialOccupancy(resourceOccupancy);
                }
                else
                {
                    // 懒建：全并行的 RunBatchPlan 一次都不会走到这里 ⇒ 省掉每批一次整表拷贝。
                    sharedOccupancy ??= new TrialOccupancy(resourceOccupancy);
                    sharedOccupancy.Touched.Clear();
                    trialOccupancy = sharedOccupancy;
                }

                var trialOccupancyPristine = resourceOccupancy;

                // ── 性能（2026-10-08 第①刀）：把隔离判据从「开了 Merge」收紧为「Merge **结构上可能发生**」 ──
                //   `scheduledTasks` / `allocationTaskShare` 的**唯一**写入方是 Merge 路径
                //   （`TryMergeOrSchedule` → `TryMergeDemandIntoTask` / `TryMergeDemandIntoStageBatch`）。
                //   而 `RunDemandSchedule` 走 Merge 路径还需：
                //     ① `allowMerge == true`；
                //     ② **非**连续份额 —— `TryMergeOrSchedule` 首部 `if (IsContinuation || NoSplitMerge) return
                //        ScheduleDemandOperations(...)`（`NoSplitMerge`＝不拆不合，P0-07 显式落实）。
                //   ⚠ **OWN-P0-02（0号位 2026-10-10）撤销第 ③ 条「工序数为 1」**：
                //     旧第 ③ 条的依据是「`FindMergeableTasks` 对多工序恒返回空 ⇒ 构造上不可能写这两张表」。
                //     该前提已被 OWN-P0-02 整改**移除**（多 Operation Stage 执行批现在**可以**合批，见
                //     `FindMergeableStageBatches` / `TryMergeDemandIntoStageBatch`）⇒ 判据必须同步放宽，
                //     否则试排会直接写真实表（**污染**）—— 这是本项整改的正确性前提，不是性能取舍。
                //   代价：多工序需求在开 Merge 时恢复两张 O(N) 表的克隆（原「多工序不白克隆」的优化随之失效）。
                //     **正确性优先**：旧优化只对「多工序恒不合批」成立，该前提已不成立。
                //   零回归边界：单工序路径逐字保留原克隆条件；关 Merge / 连续份额仍然不克隆（构造上不可能写）。
                //   2026-10-27 四十三刀：表达式**不变**，位置提到候选循环外（见 `mergeStructurallyPossible` 声明处）。
                List<FinalTaskDraft> trialTasks;
                Dictionary<string, List<(string DemandKey, decimal ShareQty)>> trialShares;
                // 2026-10-27 四十一刀：本次试排**真发生合并**时由 `RunDemandSchedule` 交回的新表（否则 null）。
                List<FinalTaskDraft>? replacedTaskTable = null;
                if (mergeStructurallyPossible)
                {
                    if (ops.Count > 1)
                    {
                        // ── 多工序合批：**必须**独立副本 ──
                        //   `TryMergeOrSchedule` 的多工序分支会把表交给 `TryMergeDemandIntoStageBatch`
                        //   （`detachTaskList: true`）做**就地**摘除 + 回插 + `AddRange` ⇒ 非写不可，且已知的
                        //   唯一写入点不在本方法的单工序分支里，收不了口子。老实拷。
                        SolverDiagnostics.CountCloneTaskList();
                        long swTasks2 = SolverDiagnostics.HotspotStart();
                        trialTasks = new List<FinalTaskDraft>(scheduledTasks);
                        SolverDiagnostics.CountCloneTaskListShape(trialTasks.Count);
                        SolverDiagnostics.HotspotEnd(swTasks2, SolverDiagnostics.Hotspot.CloneTaskList);
                    }
                    else
                    {
                        // ── 单工序：**不再预拷贝**，先别名，真合并时再换表（四十一刀）──
                        //   单工序路径对任务表的写入**只有一处**（`TryMergeOrSchedule` 的
                        //   `scheduledTasks[index] = mergedTask`），现已改为「复制一份 + 换那一条」并把新表
                        //   从 `replacedTaskTable` 交回 ⇒ 未合并时本别名**全程只读**，与拷贝副本逐位相同。
                        //   省下的是 174,595 次 × 2.2 MB ≈ 384 GB 纯 memcpy。
                        //   ⚠ 别名 ⇒ 采纳时**不得**再 `scheduledTasks.Clear(); AddRange(winnerState.Tasks)`；
                        //     故 `WroteTaskTables` 改取「真的交回了新表」，见下方 `trialStates.Add`。
                        trialTasks = scheduledTasks;
                    }

                    trialShares = CloneShares(allocationTaskShare);
                }
                else
                {
                    trialTasks = scheduledTasks;
                    trialShares = allocationTaskShare;
                }

                // 2026-10-19 性能：本批首次需要时建一次批分组索引，后续候选复用（原来每候选重建一次）。
                long swPrepIdx = SolverDiagnostics.HotspotStart();
                if (mergeStructurallyPossible && ops.Count > 1)
                {
                    // 2026-10-20 二十八刀：试排副本**不得**接管共享索引的归属（`rebindOwner:false`）。
                    //   否则一次候选试排就会把快照绑到一份**随后被丢弃**的副本上，
                    //   下一份副本（= 真表拷贝，更短）一进来就判「表变短」⇒ 整表重建。
                    batchGroupsIndex ??= BuildBatchGroupsIndex(scheduledTasks, useCache: true, rebindOwner: !isTrial);
                    // （原此处还懒建 `FinalDraftId → 下标` 表，2026-10-20 十三刀已撤销，见上方声明处实测数据。）
                }
                SolverDiagnostics.HotspotEnd(swPrepIdx, SolverDiagnostics.Hotspot.PrepIndex);

                SolverDiagnostics.HotspotEnd(swPrep, SolverDiagnostics.Hotspot.TrialPrep);

                long swDemand = SolverDiagnostics.HotspotStart();
                // ── 2026-12-16 D1-a 第二步：本候选若按「链首无 OP 段」推进过起点，
                //   把该段 LT 推成**硬下界**并入物料下界（`batchFloor` 本就是「只抬不降」的物料时间下界）。
                //   收口在 `ScheduleDemandOperationsCore` ⇒ 正排 / 倒排 / MIXED **三条路同一约束**。
                //   未推进的候选 floor 原样 ⇒ 既有行为逐字不变。
                var candidateFloor = batchFloor;
                if (effectiveStartStageByCandidate is not null
                    && effectiveStartStageByCandidate.TryGetValue(candidateIndex, out var effStartStage)
                    && !string.Equals(effStartStage, batchDemand.StartStageCode, StringComparison.Ordinal)
                    && constraints.RoutelessLeadStepsByDemand.TryGetValue(
                        batchDemand.LogicalDemandKey, out var headSteps))
                {
                    foreach (var headStep in headSteps)
                    {
                        if (headStep.FromStageCode.Length != 0
                            || !string.Equals(headStep.ToStageCode, effStartStage, StringComparison.Ordinal))
                        {
                            continue;
                        }

                        if (TryResolveRoutelessHeadFloor(
                                batchDemand, request, constraints, headStep.Legs, out var headFloor)
                            && headFloor > candidateFloor)
                        {
                            candidateFloor = headFloor;
                        }

                        break;
                    }
                }

                var produced = RunDemandSchedule(
                    batchDemand, ops, graph, candidateDirection, trialConstraints, trialOccupancy,
                    trialTasks, trialShares, demandByKey, request.PlanningStart, request.PlanningEnd,
                    candidateFloor, stageOverlap, allowMergeForThisBatch,
                    out var mergedIntoTask, out replacedTaskTable, batch.BatchDraftKey,
                    requireIdentityPreserving, trialOccupancyPristine, request, batchGroupsIndex,
                    cancellationToken);
                SolverDiagnostics.HotspotEnd(swDemand, SolverDiagnostics.Hotspot.DemandSchedule);

                // ── 2026-11-05 需求分类耗时画像（用户问「哪些类的订单最耗时间」）──
                //   `swDemand` 是 `HotspotStart()` 的返回值：**未开 scope 时为 0**（生产/CI 常规路径）
                //     ⇒ 这里先判零，零就不记，行为与改前逐字一致。
                //   记的是「本次试排为这条需求花了多少墙钟」，一次需求被 N 个候选各试排就记 N 笔
                //     ⇒ 数值口径是「为这类需求做的活」，不是「这类需求排一次多久」。
                //   纯观测：不改任何判据、不改返回值、不写 `SolveTraceNotes`；异常在
                //     `SolverDiagnostics.ProfileDemand` 内部已吞。
                if (swDemand != 0L)
                {
                    SolverDiagnostics.ProfileDemand(
                        batchDemand, ops.Count, System.Diagnostics.Stopwatch.GetTimestamp() - swDemand);
                }

                // 2026-10-27 四十一刀：单工序 Merge **真发生了** ⇒ 试排表换成那份「换过一条」的独立副本。
                //   未发生 ⇒ `replacedTaskTable == null`，`trialTasks` 仍是只读别名（内容与拷贝副本逐位相同）。
                if (replacedTaskTable is not null)
                {
                    trialTasks = replacedTaskTable;
                    // 计数口径随之变准：这里统计的是**真的发生过的整表拷贝**（旧口径是「试排次数」，几乎全是白拷）。
                    SolverDiagnostics.CountCloneTaskList();
                    SolverDiagnostics.CountCloneTaskListShape(trialTasks.Count);
                }

                // ── 2026-10-27 三十五刀 / 四十三刀：本候选占住的那几条键 → 留成**增量** ──
                //   增量 = { 被 COW 过的资源键 → 试排后它的窗表 }。未被 COW 的键在候选之间**从未变过**
                //   （COW 的定义就是「没被写就还是源表那一份」）⇒ 增量足以完整描述本候选的占用结果。
                //   串行：随后把共享表的这几条键还原回源表引用（O(k)），下一候选的 COW 判据与整表重拷逐字一致。
                //   并行：`trialOccupancy` 是本候选私有表，跑完即弃 ⇒ **不需要还原**，也**不得**还原
                //         （它的值列表正被增量引用着；从此不再有人往它上面写）。
                var occupancyDelta =
                    new Dictionary<int, List<TimeWindow>>(trialOccupancy.Touched.Count);
                foreach (var touchedResourceId in trialOccupancy.Touched)
                {
                    occupancyDelta[touchedResourceId] = trialOccupancy[touchedResourceId];
                }

                if (!parallelCandidates)
                {
                    foreach (var touchedResourceId in trialOccupancy.Touched)
                    {
                        // 源表有该键 ⇒ 指回源表那一份；源表没有 ⇒ 抹掉（= 新建一份空拷贝时它也不在表里）。
                        // 现有写入链不在表里建键（`InitializeResourceOccupancy` 预建全部资源键、
                        // `AddOccupancyWindow` 用索引器取值 ⇒ 缺键直接抛），故「源表没有」这一支正常走不到，
                        // 留着只为把「还原 = 与新建拷贝等价」这条不变式写死。
                        if (resourceOccupancy.TryGetValue(touchedResourceId, out var pristineWindows))
                        {
                            trialOccupancy[touchedResourceId] = pristineWindows;
                        }
                        else
                        {
                            trialOccupancy.Remove(touchedResourceId);
                        }
                    }
                }

                // ── 2026-10-08 第②刀：合并与否 + 合并后完成时间，均由 Merge 路径**显式上报**
                //   （`mergedIntoTask`），取代旧的「试排前后整表 PlannedEndTime 比对推断」。
                //   旧判据每次试排都要构造 `trialTasks.ToDictionary(t => t.FinalDraftId, t => t.PlannedEndTime)`
                //   —— 一次**上万个 Entry 的字典** ⇒ 实测该档单次求解 15.9 GB 托管分配的主要来源之一
                //   （38,877 次试排 × O(N)）。同时旧式「end 变了才算」若 end 恰好未变会**误判为未合并**
                //   （把已登记份额的需求记成不可行）；显式上报无此隐患。
                var merged = mergedIntoTask is not null;

                var feasible = produced.Count > 0 || merged;

                // ── P0-04（0号位 2026-10-07 (5).md）：Merge 候选必须取**合并后真实 PlannedEndTime** ──
                //   旧实现 Merge 成功给 `DateTime.MinValue`（「并入既有 Task，不产生新完成时间」）⇒
                //   `DelayMinutes(MinValue, due)` 恒 0（见 :913 短路）⇒ FORWARD 下被误评为「0 延期、完成最早」，
                //   **永远压过真实更优的另一条 Routing**，择优结果反向。
                DateTime completion;
                if (produced.Count > 0)
                {
                    completion = produced.Max(t => t.PlannedEndTime);
                }
                else if (mergedIntoTask is not null)
                {
                    // 合并成功：完成时间 = **合并后任务**的 PlannedEndTime（Merge 路径直接上报，无需再反查）。
                    completion = mergedIntoTask.PlannedEndTime;
                }
                else
                {
                    completion = DateTime.MinValue;   // 不可行候选：仅占位，SelectBestRoutingCandidate 只取可行者
                }

                var setupMinutes = produced.Sum(t => t.SetupTime);

                trialSlots[candidateIndex] = (pathKey, feasible, completion, setupMinutes, candidateDirection);

                // 2026-10-20 性能：留存本候选**试排后的完整隔离状态**（与 `trials` 逐项对齐）。
                //   胜者选用后直接采纳这份状态，取代旧实现「在真实上下文上重跑一遍」。
                trialStateSlots[candidateIndex] = new RoutingTrialState
                {
                    Feasible = feasible,
                    Completion = completion,
                    SetupMinutes = setupMinutes,
                    Direction = candidateDirection,
                    Occupancy = occupancyDelta,
                    Tasks = trialTasks,
                    Shares = trialShares,
                    Timeline = trialConstraints.ProductTimeline,
                    // 2026-10-27 四十一刀：口径从「Merge 结构上可能」收紧为「**本候选真的动过**任务/份额表」——
                    //   单工序别名路径未合并时 `Tasks` 就是真表本身，若仍置 true，采纳处
                    //   `scheduledTasks.Clear(); scheduledTasks.AddRange(winnerState.Tasks)` 会**自己清空自己**。
                    //   多工序（`ops.Count > 1`）仍走独立副本，行为与旧口径逐字一致。
                    WroteTaskTables = mergeStructurallyPossible
                                      && (ops.Count > 1 || replacedTaskTable is not null),
                    Produced = produced,
                    MergedTask = mergedIntoTask,
                    Notes = trialConstraints.TraceNotes.Count > notesBefore
                        ? trialConstraints.TraceNotes.GetRange(notesBefore, trialConstraints.TraceNotes.Count - notesBefore)
                        : new List<SolveTraceNote>()
                };
            }

            // ── 2026-10-27 四十三刀：执行候选 ──
            if (parallelCandidates)
            {
                // 第一个候选抛出的异常原样留在 `candidateFailure` 里，其余候选见到它就早退
                //   ⇒ 与串行「第一处异常即中止」同义，且不会把异常包成 `AggregateException`。
                Exception? candidateFailure = null;
                // 内层 `MergeFindTasks` 的分段扫必须退回串行（见字段注释）。
                // 用「存旧值 / 还原」而不是直接置 false：万一将来出现重入，外层标志不会被内层抹掉。
                var previousParallelActive = _candidateParallelActive;
                _candidateParallelActive = true;
                // 2026-10-27 诊断：并行批 × 候选数（放在 try 之前 ⇒ 抛异常也照样登记，口径完整）。
                SolverDiagnostics.CountCandidateDispatch(true, candidateCount);
                var swParallelWall = System.Diagnostics.Stopwatch.GetTimestamp();
                try
                {
                    Parallel.For(0, candidateCount, new ParallelOptions
                    {
                        MaxDegreeOfParallelism = Environment.ProcessorCount
                    }, i =>
                    {
                        if (Volatile.Read(ref candidateFailure) is not null) return;
                        var swCandidate = System.Diagnostics.Stopwatch.GetTimestamp();
                        try
                        {
                            RunCandidate(i);
                        }
                        catch (Exception ex)
                        {
                            Interlocked.CompareExchange(ref candidateFailure, ex, null);
                        }
                        finally
                        {
                            SolverDiagnostics.AddCandidateTrialWorkTicks(
                                System.Diagnostics.Stopwatch.GetTimestamp() - swCandidate);
                        }
                    });
                }
                finally
                {
                    SolverDiagnostics.AddCandidateParallelWallTicks(
                        System.Diagnostics.Stopwatch.GetTimestamp() - swParallelWall);
                    _candidateParallelActive = previousParallelActive;
                }


                if (candidateFailure is not null)
                {
                    ExceptionDispatchInfo.Capture(candidateFailure).Throw();
                }
            }
            else
            {
                // 2026-10-27 诊断：串行批同样登记耗时合计 —— 两分支口径一致，
                //   才能把「并行加速比」与「串行基线」直接对起来。
                SolverDiagnostics.CountCandidateDispatch(false, candidateCount);
                for (int i = 0; i < candidateCount; i++)
                {
                    var swCandidate = System.Diagnostics.Stopwatch.GetTimestamp();
                    RunCandidate(i);
                    SolverDiagnostics.AddCandidateTrialWorkTicks(
                        System.Diagnostics.Stopwatch.GetTimestamp() - swCandidate);
                }
            }

            // 按候选**下标**顺序 materialize —— 与串行逐字同序（`SelectBestRoutingCandidate` 按下标裁决）。
            for (int i = 0; i < candidateCount; i++)
            {
                trials.Add(trialSlots[i]);
                trialStates.Add(trialStateSlots[i]);
            }

            constraints.ProductTimeline = realTimeline;   // 试排结束，还原真实上下文（试排不污染；下方采纳胜者时再覆盖为胜者的时间线）

            // 试排产生的 Setup 追踪一并回滚（见上方 watermark）；
            //   2026-10-20：落定不再重跑，改为**补回胜者那一份**（`winnerState.Notes`，见步骤 4）。
            //   2026-10-27 四十三刀：并行模式下 `TraceNotes` 由各候选私有克隆承担，父对象从未被写
            //     ⇒ 本段条件恒为 false，是**逐字保留**的串行回滚。
            if (constraints.TraceNotes.Count > traceNotesWatermark)
            {
                constraints.TraceNotes.RemoveRange(
                    traceNotesWatermark, constraints.TraceNotes.Count - traceNotesWatermark);
            }

            // 2026-10-20 十次定位：步骤 3/4（择优 + 胜者状态整表换回真表）。纯观测。
            long swAdopt = SolverDiagnostics.HotspotStart();

            // 步骤 3：**本批**候选内择优（Q-1 冻结四层目标；P0-03：Routing 择优的业务单位是执行批，不是需求）。
            var winnerIndex = SelectBestRoutingCandidate(trials, batchDemand, constraints);
            if (winnerIndex < 0)
            {
                SolverDiagnostics.HotspotEnd(swAdopt, SolverDiagnostics.Hotspot.BatchAdopt);
                // 本批全部候选不可排 ⇒ 该批落不下（需求整体记 Unscheduled，见调用方聚合）。
                // P0-03：登记**首个未落定批**的下标 —— 调用方据此只对「本批及其后未试批」登记失败身份，
                //   已落定的前序批**不得**再进入 Phase4 重新展开（否则重复生产）。
                batchFailed = true;
                if (failedBatchIndex < 0) failedBatchIndex = batchIndex;
                failedBatchIndices.Add(batchIndex);
                // 2026-11-20：把**本批实际评过的候选路径**如实留痕（同一顺序）。
                //   只用于「失败批 Phase4 重试同一组路径」，**不是**选路结果 —— 胜出批仍走下方 `:3118` 登记。
                failedBatchAttemptedPaths = plannedCandidates.Count == 0
                    ? null
                    : plannedCandidates.Select(c => c.Key).ToList();
                if (failedBatchAttemptedPaths is { Count: > 0 })
                {
                    failedBatchAttemptedPathsByBatch[batch.BatchDraftKey] = failedBatchAttemptedPaths;
                }
                // ── 0号位 v2.23 §4：**批准放开**此停止点，只在后批确有独立合法可行性时继续 ──
                //   裁决原文：「不固定 5+5；…4+3+3 可作为合法候选。最终选择由原四层目标决定，
                //   不以落定批数最多为胜。」
                //   实测胜负依据：5+5 首批 5 件需 50 分钟 > 30 分钟槽 ⇒ 失败 ⇒ 整案 BatchFailed；
                //   4+3+3 首批 4 件同样失败，但后两批 3 件各占 30 分钟刚好装下 ⇒ 落 6，Phase4 再补齐 4
                //   ⇒ 10 件全落、BatchFailed=false ⇒ 在 `CompareBatchPlans` **第①层**（全部落定 > 有批落不下）
                //   胜出。不是「批数多者优先」（那是第④层）。故比较器无需改动。
                //   判据：续作链的批之间有连续身份 ⇒ 后批不独立 ⇒ 仍停止并如实登记未试批；
                //   非续作 ⇒ 每个后批用自己的候选/资源/Setup/四账独立试排，不预先判它失败。
                // ── 冻结文档 v2.3 §4.2A（2026-11-27 G4 正式冻结版）逐字 ──
                //   「每个连续份额至少表达：ContinuationKey、PI身份、StartStage/StartOperation、
                //     NetOutputQty、PlannedProcessQty、**NoSplitMerge 或等价身份保护**……」
                //   「**多个 MES 工单必须形成多个独立连续份额。**」
                //   ⇒ 身份保护是 **`NoSplitMerge`**，不是 `IsContinuation`；多个工单之间**独立**。
                //   此前用 `IsContinuation` 作停止判据，等于「以续作标志代替真实批间关系」
                //   （0号位 v1.47 逐字禁止），现按文档改为只认真实身份保护。
                if (actualDemand.NoSplitMerge)
                {
                    for (var later = batchIndex + 1; later < batches.Count; later++)
                    {
                        failedBatchIndices.Add(later);
                    }
                    break;
                }

                continue;
            }

            // 步骤 4：**采纳**选中候选的试排状态作为落定结果（2026-10-20 性能；详见本段末尾注释）。
            var winner = plannedCandidates[winnerIndex];

            // RT-002：局部修复不得换路径 —— **逐批**登记本批选中路径（P0-03 升维）。
            //   `ChosenRoutePaths`（需求 → 单一路径）是单值表，无法承载多批各自选路；
            //   `ChosenBatchRoutePaths` 按**批键**登记 ⇒ Phase4 逐批取图，不串批、不重选。
            //   单批时两表同值（`ChosenRoutePaths` 仍登记 ⇒ 既有需求级消费点行为零回归）。
            chosenBatchRoutePaths[batch.BatchDraftKey] = winner.Key;
            if (!multiBatch)
            {
                chosenRoutePaths[actualDemand.LogicalDemandKey] = winner.Key;
            }

            // P1-01：落定必须用**胜出候选自己的方向**（= 步骤 2 试排该候选时所用方向 ⇒ 试排/落定同向）。
            var winnerDirection = trials[winnerIndex].Direction;
            landedDirection = winnerDirection;

            // ── NEW-P1-01（0号位 2026-10-09《APS_V1_3_20261009.md》§三 / §六.2）：**逐批**留痕本批落定方向 ──
            //   复审判词：「`RunBatchPlan` 每个Batch选中Winner后执行 `landedDirection = winnerDirection`；
            //     循环结束仅返回**一个** `BatchPlanRunOutcome.Direction`」⇒ 「结果为**最后一个落定Batch的方向**，
            //     不能代表前面的Batch」⇒ Phase5 按**需求 Key** 消费时会用错方向。
            //   冻结模型（0号位 §三）：每个 Execution Batch **独立**做 Direction + Routing + Resource +
            //     Calendar + Setup 联合求解 ⇒ 同一需求的不同批**可以**各有各的方向，必须逐批留痕。
            //   主消费身份 = `ExecutionBatchDraftKey`（本批键）；`Direction` 仍保留（需求级回落 + 既有比较层）。
            //   ⚠ Merge 落定的批此处同样留痕：合并目标 Task 采用**本批键**（见 `TryMergeDemandIntoTask`
            //     的 `requireIdentityPreserving` 口径）⇒ 该 Task 在 Phase5 应受**本批**方向约束。
            batchDirections[batch.BatchDraftKey] = winnerDirection;

            // ── 步骤 4（2026-10-20 性能整改）：**采纳胜出候选的试排状态**，取代「在真实上下文重跑一遍」 ──
            //   旧实现：`RunDemandSchedule(...)` 在真实 `resourceOccupancy` / `scheduledTasks` /
            //     `allocationTaskShare` 上把胜者再跑一次，靠「排程确定性 ⇒ 与试排同结果」保证一致
            //     —— 同一句注释本身就是「这两遍必然等价」的书面证据。
            //     该重跑实测占 ΣPhase **29.7%**（16k 档 68,481 ms / 3,739 次；仅外层调用点，
            //     每个「候选批方案试跑」内部还会各自再付一次、未单列）⇒ 结果必然相同，重跑纯属白做。
            //   新实现：把胜者试排后**留在手里的那份隔离状态**换回真表 —— 内容逐字相同、零重算。
            //   不变式：
            //     · `WroteTaskTables == false` ⇒ 试排根本没碰任务/份额表
            //       （`ScheduleDemandOperations` 压根不接收 `scheduledTasks`）⇒ 只换占用表与时间线；
            //     · `WroteTaskTables == true`  ⇒ 试排副本已含 Merge 的全部改写 ⇒ 整表换回；
            //     · 两种情形下 `batchTasks = winnerState.Produced`，与旧落定返回值**同源同义**
            //       （Merge 成功时为空表 ⇒ 下方 `Count == 0` + `isMerged` 分支照旧）。
            //   ⚠ `occupancyPristine` 形参自此**不再被读取**：本方法不再向真实占用表增量写入，
            //     改为整表换回试排副本 ⇒ COW 脱钩诉求消失。形参保留（调用方签名与历史口径不变）。
            var winnerState = trialStates[winnerIndex];

            if (winnerState.WroteTaskTables)
            {
                // 2026-10-20 十一次定位：整表替换（决定「跨 RunBatchPlan 复用索引」是否可行）。纯观测。
                SolverDiagnostics.CountTaskTableReplaced();

                // ── 2026-10-20 十二次定位：**当初的「不做」结论已于 2026-11-05 被推翻**，原文保留见下 ──
                //   16k 档实测：整表替换 15,365 次，其中 **15,307 次逐位完全相同**（引用相等 + 同序），
                //   只有 **58 次**真有差异（且都是大批量差异，最大 17,532 个元素）。
                //   ⇒ 99.6% 的 `Clear() + AddRange` 是**内容上的空操作**（试排从不改写任务表）。
                //   当时的判断：15,365 次合计只有 328 ms（`BatchAdopt` ≈ ΣPhase 的 0.5%），
                //     而「判断是否为空操作」本身要 O(N) 逐位比对 ⇒ 省下的和付出的等量 ⇒ **不做**。
                //   ⚠ **该前提在 2026-11-05 已不成立**：① 比对已于三十八刀向量化（成本降一个数量级）；
                //     ② 域规模从 16k 涨到 15.5 万需求、表长随之翻倍，O(N) 项占比从 0.5% 升到采样实测的
                //     「整表替换 + 清表」合计 **约 36%**（20 次 `dotnet-stack` 采样，3/11 + 1/11）⇒ 已执行下方优化。
                // ── 2026-10-20 二十七刀：采纳前把批分组索引缓存**就地对齐** ──
                //   胜者那份表 = 旧表「摘掉锚点批 + 追加合批链」⇒ 表变短 ⇒ 增量缓存的前缀比对必然失败、
                //   回落整表重建（实测 3,602 次 × 574 µs = 2,069 ms，其中「表变短」2,998 次全出自本处）。
                //   等价性与失败回落见 `TryReconcileBatchGroupsBeforeReplace` 注释。
                // ── 2026-11-05：**内容逐位相同 ⇒ 整表替换是空操作，直接跳过** ──
                //   【为什么现在才做】2026-10-20 那轮测过「跳过空替换」，结论是「比对本身也要 O(N)，
                //     省下的与付出的等量 ⇒ 不做」。该结论的前提是**逐元素带分支比对**。
                //     2026-10-27 三十八刀把比对向量化后（`SameReferences` 走 `Span<nint>.SequenceEqual`，
                //     一次比 16/32 字节），比对成本约为「带写屏障的整表拷贝」的 1/8~1/16 ⇒ 前提已不成立。
                //   【等价性】两者长度相同且逐元素同引用同序 ⇒ 替换前后 `scheduledTasks` **逐位相同**；
                //     长度不同（含 0 对 N）⇒ `SameReferences` 返回 false、走原路径，行为与改前逐字一致。
                //   `TryReconcileBatchGroupsBeforeReplace` 对「两张相同的表」是恒等变换（索引本就镜像该表）
                //     ⇒ 与跳过整表替换同步跳过，不会留下错误分组。
                //   【计数口径不变】上方 `CountTaskTableReplaced()` 仍按原位置照常登记（原子操作数，非耗时口径）。
                var adoptTableSame = SameReferences(
                    CollectionsMarshal.AsSpan(scheduledTasks),
                    CollectionsMarshal.AsSpan(winnerState.Tasks));

                if (!adoptTableSame)
                {
                    long swReconcile = SolverDiagnostics.HotspotStart();
                    TryReconcileBatchGroupsBeforeReplace(scheduledTasks, winnerState.Tasks);
                    SolverDiagnostics.HotspotEnd(swReconcile, SolverDiagnostics.Hotspot.BatchGroupAdoptReconcile);

                    scheduledTasks.Clear();
                    scheduledTasks.AddRange(winnerState.Tasks);
                }
                allocationTaskShare.Clear();
                foreach (var kv in winnerState.Shares)
                {
                    allocationTaskShare[kv.Key] = kv.Value;
                }
            }

            // ── 2026-10-27 三十五刀：**只回灌增量** ──
            //   `winnerState.Occupancy` 现在是**增量**（本候选 COW 脱钩过的那几条键），不再是整表副本。
            //   未在增量里的键在整个候选循环内始终与源表**同一引用**（COW 的定义）⇒ 内容本就未变。
            //   ⚠ 因此这里**不能**再有 `resourceOccupancy.Clear()`：那会把没进增量的键一并抹掉。
            foreach (var kv in winnerState.Occupancy)
            {
                resourceOccupancy[kv.Key] = kv.Value;
                // 防御性：保持共享表与真表同视。2026-10-27 四十三刀：共享表改为**懒建**，
                //   全并行时它根本不存在（每个候选自建一份）⇒ 这里必须判空；为 null 时无需同步，
                //   将来第一次走串行分支会直接从已更新的 `resourceOccupancy` 重建。
                if (sharedOccupancy is not null) sharedOccupancy[kv.Key] = kv.Value;
            }

            constraints.ProductTimeline = winnerState.Timeline;
            constraints.TraceNotes.AddRange(winnerState.Notes);

            SolverDiagnostics.HotspotEnd(swAdopt, SolverDiagnostics.Hotspot.BatchAdopt);

            var batchTasks = winnerState.Produced;

            // 第5轮Merge修复：Merge成功时返回空List，但Demand已进入TaskShare，不应标记为Unscheduled
            if (batchTasks.Count == 0)
            {
                // ── C2（0号位 2026-11-06《bc1e80c BATCH02裁定与Phase2精准整改指令》§3 C2）──
                //   **按本批实际落定判成功，不得用「历史份额表里存在同一 Demand」冒充**。
                //   旧写法 `allocationTaskShare.Values.Any(...)` 扫的是**整张历史份额表**：
                //     更早的批（甚至别的执行批）留下的同一 `DemandKey` 份额，会把**本批失败**
                //     误判成「Merge 成功」⇒ 本批既不产出 Task、也不登记失败 ⇒ 静默丢量。
                //   新判据（两条都要满足）：
                //     ① 内层试排确实产生了 Merge 目标 Task（`winnerState.MergedTask != null`）；
                //     ② **该目标 Task 的份额表里确实登记了本需求**（本批写进去的那条）。
                //   任一不满足 ⇒ 判本批失败并记 `failedBatchIndex`，由既有失败出口如实登记未排净量。
                var mergedTarget = winnerState.MergedTask;
                bool isMerged = mergedTarget is not null
                    && allocationTaskShare.TryGetValue(mergedTarget.FinalDraftId, out var mergedShares)
                    && mergedShares.Any(s => s.DemandKey == actualDemand.DemandKey
                                          || s.DemandKey == actualDemand.LogicalDemandKey);

                if (!isMerged)
                {
                    batchFailed = true;
                    if (failedBatchIndex < 0) failedBatchIndex = batchIndex;
                    failedBatchIndices.Add(batchIndex);

                    // ── 0号位 v2.24 §4.2（2026-12-08 改判）：**「有 Merge 目标」不等于「后批不可行」** ──
                    //   v2.23 的判据是「找到目标但份额表没写进本批 ⇒ 同一目标接不下后批 ⇒ 停」。
                    //   0号位 判其证据不足：
                    //     · 不证明该目标接不下**更小的批**（后批净量可能更小）；
                    //     · 不证明后批**不能另选资源/目标**。
                    //   现改为：只有**真实身份保护**才停（冻结文档 v2.3 §4.2A：连续份额的
                    //   身份保护是「`NoSplitMerge` 或等价」，且「多个 MES 工单必须形成多个独立
                    //   连续份额」）；`IsContinuation` 只是「这是既存连续份额」的标记，
                    //   **不构成批间依赖**，故不再作停止判据（0号位 v1.47「不以续作标志代替真实批间关系」）。
                    //   其余一律继续试后批 —— 真排不下的后批会自己失败并如实登记，
                    //   失败信息只会更全（多一条真实尝试），不会更少。
                    if (actualDemand.NoSplitMerge)
                    {
                        for (var later = batchIndex + 1; later < batches.Count; later++)
                        {
                            failedBatchIndices.Add(later);
                        }
                        break;
                    }

                    continue;
                }

                // 2026-10-28：记下被合并后的目标 Task（含其所属需求）—— 外层据此回写**双方**完成时间。
                mergedTargets.Add((mergedTarget!.SourceDraftId, mergedTarget.PlannedStartTime, mergedTarget.PlannedEndTime));

                // ── C3（0号位 §3 C3）：**合并落定的批也要计入本方案完工时刻** ──
                //   旧实现只在 `batchTasks.Count > 0` 时更新 `planCompletion` ⇒ 纯合并方案（全部批都靠合并落定）
                //   `planCompletion` 停在 `DateTime.MinValue`，却照样参加 `CompareBatchPlans` 的交期比较
                //   ⇒ 「没排」被当成「排得最早」，必然胜出。
                //   修法：合并落定批以**目标 Task 的真实结束时刻**计入（与内层 Routing 试排对
                //   `mergedIntoTask` 用合并后 End 的既有纪律一致，不做二次累计）。
                if (mergedTarget.PlannedEndTime > planCompletion)
                {
                    planCompletion = mergedTarget.PlannedEndTime;
                }

                // v2.21 §3.1-3：本批成功（Merge 落定同样消耗共享供给）⇒ 累计本批预留，后续批看得到。
                foreach (var r in batchSupplyReservations)
                {
                    batchSupplyAccumulated[r.Key] = batchSupplyAccumulated.GetValueOrDefault(r.Key) + r.Value;
                }
                // v2.23 §2.1：逐来源明细同步累计（提交点按它提交，不再 FIFO 重推）。
                foreach (var d in batchSupplyReservationDetails)
                {
                    batchSupplyAccumulatedDetails[d.Key] =
                        batchSupplyAccumulatedDetails.GetValueOrDefault(d.Key) + d.Value;
                }

                // 2026-12-16：Merge 落定同样计入已落定净量（与上面预留累计同一落定点）。
                landedAttemptQty += batch.NetOutputQty;

                // Merge 成功：本批无新 Task（份额已并入既有 Task），继续下一批。
                landedBatchIndices.Add(batchIndex);
                continue;
            }

            // 2026-12-16：新 Task 落定同样计入已落定净量（与下面预留累计同一落定点）。
            landedAttemptQty += batch.NetOutputQty;

            landedBatchIndices.Add(batchIndex);
            SolverDiagnostics.CountTaskTableAppended();
            scheduledTasks.AddRange(batchTasks);
            newTasks.AddRange(batchTasks);
            setupTotal += batchTasks.Sum(t => t.SetupTime);

            // v2.21 §3.1-3：本批成功 ⇒ 累计本批预留，后续批在同一方案内看得到已占用份额。
            foreach (var r in batchSupplyReservations)
            {
                batchSupplyAccumulated[r.Key] = batchSupplyAccumulated.GetValueOrDefault(r.Key) + r.Value;
            }
            // v2.23 §2.1：逐来源明细同步累计。
            foreach (var d in batchSupplyReservationDetails)
            {
                batchSupplyAccumulatedDetails[d.Key] =
                    batchSupplyAccumulatedDetails.GetValueOrDefault(d.Key) + d.Value;
            }

            var batchEnd = batchTasks.Max(t => t.PlannedEndTime);
            if (batchEnd > planCompletion)
            {
                planCompletion = batchEnd;
            }
        }

        // v2.21 §3.1-3：把本方案内**逐批实际预留**回传给落定调用方（试排调用方不传 sink）。
        if (reservationSink is not null)
        {
            foreach (var kv in batchSupplyAccumulated)
            {
                reservationSink[kv.Key] = reservationSink.TryGetValue(kv.Key, out var existing)
                    ? existing + kv.Value
                    : kv.Value;
            }
        }

        // v2.23 §2.1：逐来源明细同点回传（提交点照此提交，禁止再按已消费总量 FIFO 重推）。
        if (reservationDetailSink is not null)
        {
            foreach (var kv in batchSupplyAccumulatedDetails)
            {
                reservationDetailSink[kv.Key] = reservationDetailSink.TryGetValue(kv.Key, out var existing)
                    ? existing + kv.Value
                    : kv.Value;
            }
        }

        return new BatchPlanRunOutcome(batchFailed, newTasks, setupTotal, planCompletion, failedBatchIndex,
            landedDirection, batchDirections, mergedTargets, failedBatchAttemptedPaths,
            failedBatchIndices, landedBatchIndices, failedBatchAttemptedPathsByBatch);
    }

    /// <summary>
    /// 2026-10-20（第二刀）：批方案择优的**胜出者试排状态**（落定阶段直接采纳，取代真实表重跑）。
    ///
    /// 每个字段都是「在**克隆缓冲**上完整跑完该批方案后留在手里的那份」——
    ///   与「在真实表上跑同一批方案」内容逐字相同，只差对象身份（候选试排均从同一份真实快照出发）。
    /// </summary>
    private sealed class BatchPlanTrialState
    {
        /// <summary>胜出的批方案（供调用方登记批键/批数量）。</summary>
        public ExecutionBatchFormation Formation = null!;

        /// <summary>`RunBatchPlan` 的原始返回值（新产 Task / 失败批下标 / 逐批方向等）。</summary>
        public BatchPlanRunOutcome Outcome;

        /// <summary>
        /// 试跑后的资源占用表（已含本批方案的全部写入）。
        ///   ⚠ 2026-11-10 B-01：类型收窄为 <see cref="TrialOccupancy"/>，只为暴露它自带的
        ///   <see cref="TrialOccupancy.Touched"/>（本次试排 COW 脱钩过的资源键）。
        ///   未脱钩的键与真表**同一引用**、内容未变 ⇒ 采纳时只回灌 `Touched` 即可，
        ///   不必再对整表 `Clear()` + 逐条重写（实测那一步占 LandingRun 71.8%）。
        /// </summary>
        public Dictionary<int, List<TimeWindow>> Occupancy = null!;

        /// <summary>试跑后的任务表（独立副本，取自 `_trialTaskBufferPool` 的复用缓冲）。</summary>
        public List<FinalTaskDraft> Tasks = null!;

        /// <summary>试跑后的份额表（同上，独立副本）。</summary>
        public Dictionary<string, List<(string DemandKey, decimal ShareQty)>> Shares = null!;

        /// <summary>试跑后的产品时间线（末批胜者时间线）。</summary>
        public ResourceProductTimeline Timeline = null!;

        /// <summary>本次试跑产生的 trace 增量（按水位切片；采纳时补回真表）。</summary>
        public List<SolveTraceNote> Notes = null!;

        /// <summary>
        /// 本次试跑对该需求写的 **Phase2 自报出口正文**（`ConstraintContext.Phase2BlockedDetails` 里本需求那条）。
        ///   2026-11-26：候选试排各写自己那份克隆上下文 ⇒ 采纳时必须把**胜者这条**补回父上下文，
        ///   否则 `P2_BATCH_NOT_LANDED` 的内层明细会**整体消失**。
        ///   ⚠ 只回填本需求一条，不做整表拷贝（该表按需求键隔离，本需求只会有一条）。
        /// </summary>
        public string? BlockedDetail;

        /// <summary>
        /// 2026-12-04（I-07）：本候选**结构化出口诊断**（`Phase2BlockDiagnostics` 本需求那条）。
        ///   `ShallowCloneForTrial` 给每个候选一份新字典 ⇒ 采纳时若不回填，父上下文的
        ///   结构化根因会**整体消失**（只剩文本 `BlockedDetail`，Phase5 又得按文本猜根因，
        ///   正是 0号位 明令禁止的「按码名/文本伪归因」）。
        /// </summary>
        public Phase2BlockDiagnostic? BlockedDiagnostic;

        /// <summary>试跑写进的一次性选路副本（采纳时回填真表）。</summary>
        public Dictionary<string, RoutePathKey> ChosenBatchRoutePaths = null!;

        /// <summary>同上（需求级选路表）。</summary>
        public Dictionary<string, RoutePathKey> ChosenRoutePaths = null!;

        /// <summary>
        /// 0号位 v2.23 §2.1：本候选**逐批实际预留**（数量，按子件汇总）。
        ///   旧实现只在「直接落定」分支传 sink；候选被采纳时这份信息整体丢失，
        ///   只能按落定净量重新推导 ⇒ 与检查时选中的来源不是同一份。
        /// </summary>
        public Dictionary<string, decimal> Reservations = null!;

        /// <summary>0号位 v2.23 §2.1：与 <see cref="Reservations"/> 同源的**逐来源明细**。</summary>
        public Dictionary<(string ChildKey, string SourceId), decimal> ReservationDetails = null!;
    }

    // ── 2026-10-27 四十五刀：批方案候选的**任务表缓冲池**（复用，不每次新分配）──
    //   【改什么】`SelectBestBatchPlan` 原先每个候选 `new List<FinalTaskDraft>(scheduledTasks)`。
    //     表长随排程推进单调变长（PV190 现场 15 万~31 万条）⇒ 单次 1.2~2.5 MB **必然进 LOH**，
    //     每批 2 个候选、共 28,970 次 ⇒ 累计约 **35~70 GB** 纯大对象分配。
    //   【为什么复用是等价改动】内容仍是「试排起点表的逐条拷贝」（`Clear()` + `AddRange` ⇒
    //     元素引用与次序逐位相同，只是不再新分配数组）；下游只读内容、不认对象身份
    //     （唯一例外见下）。
    //   【⚠ 唯一必须守住的不变式】缓冲在**下一次** `SelectBestBatchPlan` 调用时会被覆盖 ⇒
    //     胜者那份 `Tasks` 必须在本次调用返回后、下一次调用之前被消费完。
    //     事实核查：`:1269` `TryReconcileBatchGroupsBeforeReplace` + `:1272` `Clear()/AddRange`
    //     都在 `SelectBestBatchPlan` 返回后**同一段代码内**立即执行，中间无其它调用 ⇒ 成立。
    //   按候选下标各留一份（并行时两个候选同时持有，绝不能共用同一份）。
    private readonly List<List<FinalTaskDraft>> _trialTaskBufferPool = new();

    // ── 2026-10-27 A/B 实测结论（PV190 10 分钟档，同会话四跑，300→600 s 窗口）──
    //   run27 两刀全关 45.6/s｜run28 只开缓冲池 45.3/s｜run29 撤销后确认 40.4/s｜run26 两刀全开 33.0/s
    //   ⚠ run28 与 run29 是**同一份代码**（`APS_P2_SHARE_BASE=0` 等价于代码已删），
    //     300→600 s 完成数 13,197 vs 12,174 ⇒ **本机当场噪声底 ≈8%**。读任何差别先扣这 8%。
    //   ⇒ 四十五刀「试排缓冲复用」**落在噪声内、吞吐与基准持平**，分配 −18% ⇒ 保留。
    //   ⇒ 四十七刀「共享底表」**吞吐 −18%~−27%**（超出噪声；分配最低却更慢）⇒ **已撤销**。
    //   ⇒ **「每次试排整表拷贝」不是瓶颈**这条假设作废。别再往"省拷贝"这个方向做。

    /// <summary>
    /// 取第 <paramref name="slot"/> 号试排任务表缓冲，内容重置为 <paramref name="source"/> 的逐条拷贝。
    /// 容量只增不减（`Clear()` 保留 Capacity）⇒ 后续批次不再分配数组。
    /// </summary>
    private List<FinalTaskDraft> RentTrialTaskBuffer(int slot, List<FinalTaskDraft> source)
    {
        while (_trialTaskBufferPool.Count <= slot)
        {
            _trialTaskBufferPool.Add(new List<FinalTaskDraft>());
        }

        var buffer = _trialTaskBufferPool[slot];
        buffer.Clear();
        buffer.AddRange(source);
        return buffer;
    }

    /// <summary>
    /// P1-01：在**有界候选批方案**之间做四层目标择优（0号位 (7).md §八「进入已经存在的
    ///   Direction + Routing + Resource + Calendar + Setup 联合评价」）。
    ///
    /// 每个候选在**克隆缓冲**上跑一次完整批循环（<see cref="RunBatchPlan"/>）—— 这就是「联合评价」：
    ///   方向、路由、资源、日历、Setup 全部真实参与排程，再由结果比较。
    /// 比较顺序（<see cref="CompareBatchPlans"/>）：① 全部批落定 &gt; 有批落不下 → ② 延期短 →
    ///   ③ 交期（受 Direction 控制）→ ④ Setup 总量小 → ④ 批数少（在制/Setup 更少，与 V1 基线 nMin 同向）。
    ///
    /// **零回归保证**：候选列表首元素 = V1 基线（nMin）；在第 ④ 层「批数少者优先」下基线恒不劣于
    ///   更多批的候选（除非候选在 ①②③ 层严格更优）⇒ 无改善时基线胜出，既有行为逐字保留。
    ///
    /// 试跑隔离：`constraints.ProductTimeline` 逐候选 clone/restore；`TraceNotes` 按水位回滚；
    ///   `ChosenBatchRoutePaths` / `ChosenRoutePaths` 写进**一次性副本**（不污染真实选路登记表）。
    ///
    /// 2026-10-20（第二刀）：返回**胜出候选的完整试排状态**（<see cref="BatchPlanTrialState"/>），
    ///   调用方据此直接采纳为落定结果，不再在真实表上把同一批方案重跑一遍。
    /// </summary>
    private BatchPlanTrialState SelectBestBatchPlan(
        List<ExecutionBatchFormation> candidates,
        LogicalProductionDemand actualDemand,
        List<(RoutePathKey Key, RoutingGraph Graph, List<OperationNode> Ops)> plannedCandidates,
        string direction,
        ConstraintContext constraints,
        Dictionary<int, List<TimeWindow>> resourceOccupancy,
        List<FinalTaskDraft> scheduledTasks,
        Dictionary<string, List<(string DemandKey, decimal ShareQty)>> allocationTaskShare,
        Dictionary<string, LogicalProductionDemand> demandByKey,
        DomainSolveRequest request,
        DateTime dynamicMaterialFloor,
        StageOverlapParams stageOverlap,
        bool mergeAllowed,
        BatchPolicyRuleSnapshot? policy,   // R-2：经济软层需要经济 Min/Max/Preferred
        CancellationToken cancellationToken = default,   // 2026-10-26 第十二刀：取消令牌（透传给每个候选的 `RunBatchPlan`）
        IReadOnlyDictionary<int, string>? effectiveStartStageByCandidate = null)   // 2026-12-16 D1-a 第二步：原样透传给 `RunBatchPlan`
    {
        var realTimeline = constraints.ProductTimeline;
        var traceNotesWatermark = constraints.TraceNotes.Count;

        // ── 2026-10-27 四十四刀：两个批方案候选**并行**试排 ──
        //   【为什么终于落在这一层】`BatchPlanTrial` 占 Phase2 的 67%；而 `RunBatchPlan` 进来时候选数恒为 1
        //     （四十三刀实测 `[SHAPE] 平均候选数=1.00`、`并行批=0`）。真正的多候选就在这里：
        //     每批恰好 2 个批方案候选（`BatchPlanTrial` 30,184 ÷ `LandingRun` 15,092 = 2.0）。
        //   【为什么不给每个候选复制一份索引】批分组索引实测 4,226 个桶（16k 档）~ 8,050（PV190 回滚键数峰值），
        //     每批复制 = 15,092 × 4,226 ≈ 6,400 万个 `List` 分配 —— 正是十四刀花力气杀掉的成本，复刻等于开倒车。
        //     改用**两份状态各自增量维护**：元数据共用同一个 `Snapshot` `List` 实例（试排路径只读、从不追加），
        //     副状态跨批复用，每批只补「上一批之后新增的尾巴」= O(增量) ≈ 51 µs/批。
        //   【为什么用专用 Thread 而不是 Parallel.For】`_bgTls` 是 `[ThreadStatic]`，必须「设一次、跑到底」；
        //     `Parallel.For` 允许迭代中途换线程 ⇒ 会把状态串到别的候选上。
        //   【回退条件】主状态没有可用快照（首个需求、或刚被置无效）⇒ 副状态打不了底 ⇒ 退回原串行，行为不变。
        var parallelTrials = CandidateParallelismEnabled
                             && candidates.Count == 2
                             && _bgTls is null
                             && _bgReal.SnapshotValid;

        // 2026-10-27 四十四刀自证：这两个数才是「并行到底有没有跑」的唯一凭据（四十三刀就是栽在没量这个）。
        SolverDiagnostics.CountOuterBatchPlanDispatch(parallelTrials);

        var results = new BatchPlanTrialState?[candidates.Count];

        // 单候选执行体：串行/并行共用同一份代码，避免两套逻辑走偏（这是等价性的前提）。
        void RunCandidate(int i, ConstraintContext ctx, bool isSecondary)
        {
            // 性能计数（§九「BatchPlanCandidate 试跑次数」）：每个批方案候选 ⇒ 一次完整 RunBatchPlan 试跑。
            SolverDiagnostics.CountBatchPlanCandidateTrial();

            if (isSecondary)
            {
                _bgTrial ??= new BatchGroupState();
                SyncBatchGroupStateToRealSnapshot(_bgTrial);
            }

            long swTimeline = SolverDiagnostics.HotspotStart();
            ctx.ProductTimeline = realTimeline.Clone();
            SolverDiagnostics.HotspotEnd(swTimeline, SolverDiagnostics.Hotspot.TimelineClone);

            var trialOccupancy = CloneOccupancy(resourceOccupancy, out var trialOccupancyPristine);

            // ── 2026-10-27 四十七刀「共享底表」**已撤销**（当日 A/B 实测：吞吐 −18%~−27%，见 `_trialTaskBufferPool` 上方结论）──
            //   撤销原因不是它不安全，而是**前提假设本身错了**：把整表拷贝去掉之后试排并没有变快。
            //   ⇒ 试排的开销不在「拷表」，在下游 `RunBatchPlan` 本身（占 Phase2 ≈70%）。
            //   保留四十五刀「复用缓冲」：吞吐与基准持平、分配 −18%，不亏。

            // 性能计数（§九「CloneTaskList 次数」）：真正的全量任务表复制（O(N)）。
            SolverDiagnostics.CountCloneTaskList();
            long swTasks = SolverDiagnostics.HotspotStart();
            // 2026-10-27 四十刀（**已撤销**）：理由见 `RunBatchPlan` 同处注释 —— 粒度太小，并行反而更慢。
            // 2026-10-27 四十五刀：改为**复用缓冲**（按候选下标各一份）。内容仍是逐条拷贝 ⇒ 语义不变；
            //   省掉的是每次 1.2~2.5 MB 的 LOH 分配。
            //   ⚠ 本缓冲会在下一次 `SelectBestBatchPlan` 调用时被覆盖（见 `_trialTaskBufferPool` 注释）。
            var trialTasks = RentTrialTaskBuffer(i, scheduledTasks);
            // 2026-10-27 形状探针：整表拷贝的实际长度（本表随排程推进单调变长 ⇒ 解释「越跑越慢」）。纯观测。
            SolverDiagnostics.CountCloneTaskListShape(trialTasks.Count);
            SolverDiagnostics.HotspotEnd(swTasks, SolverDiagnostics.Hotspot.CloneTaskList);

            var trialShares = CloneShares(allocationTaskShare);
            // 一次性副本：试跑**不得**污染真实选路登记表（P0-03 逐批登记只在落定批上发生）。
            // ── 2026-11-10 B-01（0号位《63c130e1 Batch Code Audit Guidance v1.0》§四 B-01）──
            //   原来这里是 `new Dictionary<>(ctx.ChosenBatchRoutePaths)` —— **全量深拷贝**。
            //   实测（20k 档）：落定阶段把这两张表回填回去要 **18,710 ms = LandingRun 的 78.2%**，
            //     而拷贝这边同样是 O(全量) × 每需求 ⇒ 整体 O(n²)（折全量约 1560 秒）。
            //   事实核查：**`RunBatchPlan` 对这两个入参只写不读** ——
            //     全文件对 `chosenBatchRoutePaths` / `chosenRoutePaths` 只有 `:2991` / `:2994` 两处写入，
            //     无任何读取点，也不再向下传递。
            //   ⇒ 试跑副本**不需要携带历史内容**，给空表即可；落定时 `:1668` 回填的就正好是「本批增量」，
            //     与原来「整表回填 = 回填增量」的语义**逐字等价**（那句注释本来就论证过这一点）。
            //   ⚠ **不变式**：若将来给 `RunBatchPlan` 加了对这两个表的**读取**，必须先改回全量拷贝，
            //     否则会读到空表。本注释即为该约束的锚点，改读取逻辑时请一并更新。
            var trialChosenBatch = new Dictionary<string, RoutePathKey>(StringComparer.Ordinal);
            var trialChosen = new Dictionary<string, RoutePathKey>(StringComparer.Ordinal);

            // 本候选试跑前的 trace 水位：增量按此切片留存（胜出者采纳时补回真表）。
            var notesBefore = ctx.TraceNotes.Count;

            long swBatchTrial = SolverDiagnostics.HotspotStart();
            BatchPlanRunOutcome outcome;
            // 0号位 v2.23 §2.1：试跑也**收集**逐批预留（数量 + 逐来源明细）。
            //   旧实现只在直接落定时传 sink ⇒ 多候选胜者被采纳后拿不到预留，只能按落定净量重推。
            var trialReservations = new Dictionary<string, decimal>(StringComparer.Ordinal);
            var trialReservationDetails = new Dictionary<(string ChildKey, string SourceId), decimal>();
            // 2026-10-20 二十八刀：**试排覆盖层** —— 副本要看的批分组 = 共享索引（真表那一段）+ 副本尾巴。
            //   尾巴**临时**并进共享索引，本候选跑完立刻按长度回滚 ⇒ 共享索引恒等于真表、且不重建。
            BeginBatchGroupsOverlay();
            try
            {
                outcome = RunBatchPlan(
                    candidates[i].Batches, actualDemand, plannedCandidates, direction, ctx,
                    trialOccupancy, trialTasks, trialShares, demandByKey, request,
                    dynamicMaterialFloor, stageOverlap, mergeAllowed, trialChosenBatch, trialChosen,
                    trialOccupancyPristine, isTrial: true,
                    reservationSink: trialReservations,
                    reservationDetailSink: trialReservationDetails,
                    cancellationToken: cancellationToken,
                    effectiveStartStageByCandidate: effectiveStartStageByCandidate);
            }
            finally
            {
                RollbackBatchGroupsOverlay();
            }

            SolverDiagnostics.HotspotEnd(swBatchTrial, SolverDiagnostics.Hotspot.BatchPlanTrial);

            // 先**全量**留存，胜负留到两个候选都跑完再判（并行下不能边跑边比）。
            results[i] = new BatchPlanTrialState
            {
                Formation = candidates[i],
                Outcome = outcome,
                Occupancy = trialOccupancy,
                Tasks = trialTasks,
                Shares = trialShares,
                // `RunBatchPlan` 结束时 `ctx.ProductTimeline` 已是本候选末批胜者的时间线
                //   （内部逐批 `winnerState.Timeline` 覆盖）⇒ 即「落定后应当持有的那份」。
                Timeline = ctx.ProductTimeline,
                Notes = ctx.TraceNotes.Count > notesBefore
                    ? ctx.TraceNotes.GetRange(notesBefore, ctx.TraceNotes.Count - notesBefore)
                    : new List<SolveTraceNote>(),
                // 2026-11-26：本候选**自己那份**自报出口正文（只取本需求这一条）。
                BlockedDetail = ctx.Phase2BlockedDetails.TryGetValue(actualDemand.LogicalDemandKey, out var bd)
                    ? bd
                    : null,
                // 2026-12-04（I-07）：结构化诊断与文本同源同键，一并捕获（采纳时回填）。
                BlockedDiagnostic = ctx.Phase2BlockDiagnostics.TryGetValue(actualDemand.LogicalDemandKey, out var diag)
                    ? diag
                    : null,
                ChosenBatchRoutePaths = trialChosenBatch,
                ChosenRoutePaths = trialChosen,
                // v2.23 §2.1：本候选逐批实际预留（数量 + 逐来源明细），采纳时按同一份提交。
                Reservations = trialReservations,
                ReservationDetails = trialReservationDetails
            };
        }

        if (parallelTrials)
        {
            // 内层 `MergeFindTasks` 的 16 路分段扫必须让位（否则 2 × 16 = 32 路互相抢核，实测更慢）。
            var previousParallelActive = _candidateParallelActive;
            _candidateParallelActive = true;

            // 候选 1 的上下文隔离：`ProductTimeline` + `TraceNotes` 各给一份新的；
            //   其余字段（日历/占用/锁定…）全程只读 ⇒ 浅拷贝共用引用即可（见 `ShallowCloneForTrial`）。
            var secondaryContext = constraints.ShallowCloneForTrial();
            System.Exception? workerFailure = null;

            var worker = new System.Threading.Thread(() =>
            {
                _bgTls = _bgTrial ??= new BatchGroupState();
                try
                {
                    RunCandidate(1, secondaryContext, isSecondary: true);
                }
                catch (System.Exception ex)
                {
                    workerFailure = ex;
                }
                finally
                {
                    _bgTls = null;
                }
            })
            {
                IsBackground = true,
                Name = "LPS-P2-BatchPlanCandidate"
            };
            worker.Start();

            try
            {
                RunCandidate(0, constraints, isSecondary: false);
            }
            finally
            {
                _bgTls = null;
            }

            worker.Join();
            _candidateParallelActive = previousParallelActive;

            if (workerFailure is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(workerFailure).Throw();
            }
        }
        else
        {
            for (int i = 0; i < candidates.Count; i++)
            {
                RunCandidate(i, constraints, isSecondary: false);
            }
        }

        constraints.ProductTimeline = realTimeline;   // 试跑结束，还原真实上下文
        if (constraints.TraceNotes.Count > traceNotesWatermark)
        {
            constraints.TraceNotes.RemoveRange(
                traceNotesWatermark, constraints.TraceNotes.Count - traceNotesWatermark);
        }

        // ── BATCH-02.5（0号位 e31a6fb §3）：**零进展的候选不得胜出** ──
        //   实测背景：把「1 批」加入候选后，某些需求 1 批在试排里第一个批就失败
        //     （`FailedBatchIndex == 0`，一个批都没落定），但 `CompareBatchPlans` 只看目标与批数
        //     ⇒ 它照样可能胜出 ⇒ 该需求最终**一条 Task 都没有**（`反证9` 实测即为空结果）。
        //   ⇒ 比较前先剔除「零进展」候选；**部分成功仍可参与**（不改变既有部分落定语义）。
        //   全部候选都是零进展时，保持原口径（靠前者胜 = 基线），由既有失败出口如实登记未排量。
        BatchPlanTrialState? best = null;
        var bestIndex = -1;
        for (int i = 0; i < candidates.Count; i++)
        {
            var trial = results[i]!;
            if (trial.Outcome.BatchFailed && trial.Outcome.FailedBatchIndex == 0 && trial.Outcome.NewTasks.Count == 0)
            {
                continue;
            }
            if (best is null
                || CompareBatchPlans(trial.Outcome, trial.Formation, best.Outcome, best.Formation,
                                     constraints, actualDemand, policy) < 0)
            {
                best = trial;
                bestIndex = i;
            }
        }

        // `candidates.Count > 1`（调用方唯一入口）+ 首个候选必被 `best is null` 收下 ⇒ best 非空。
        if (best is null)
        {
            // 全部候选都是「零进展」⇒ 保持原口径：靠前者（= 基线）胜，由既有失败出口登记未排量。
            best = results[0]!;
            bestIndex = 0;
        }

        // ── 0号位 v1.47 §4.2（2026-12-09）：候选比较的**可核证据** ────────────────
        //   原回执拿「P4 事后补齐到 10」反推「P2 比较器第①层胜出」，但比较发生在 P2，
        //   P4 事后补齐不能证明选择因果。这里把**本需求实际候选**、各候选的真实落定态与胜者
        //   一并留痕，供核证「比较键 → 胜者」的因果。
        //   ⚠ 只留痕：不改权重、不改选择逻辑、不另造评分（0号位 逐字「不改既有权重、不另造评分」）。
        if (candidates.Count > 1)
        {
            // 比较键：① BatchFailed（全部落定 > 有批落不下）；② DelayMinutes（延期短者优先）。
            //   两者都随候选输出，读的人可直接复算 CompareBatchPlans 前两层的胜负。
            var dueBoundForTrace = constraints.EffectiveDueJudgementBound(actualDemand);
            var sb = new System.Text.StringBuilder();
            sb.Append("候选数=").Append(candidates.Count).Append(";胜者=#").Append(bestIndex);
            for (var i = 0; i < candidates.Count; i++)
            {
                var r = results[i];
                if (r is null)
                {
                    sb.Append("|#").Append(i).Append(":null");
                    continue;
                }
                var qty = 0m;
                foreach (var t in r.Outcome.NewTasks) qty += t.Quantity;
                sb.Append("|#").Append(i)
                  .Append(":failed=").Append(r.Outcome.BatchFailed ? 1 : 0)
                  .Append(",failedIdx=").Append(r.Outcome.FailedBatchIndex)
                  .Append(",tasks=").Append(r.Outcome.NewTasks.Count)
                  .Append(",qty=").Append(qty.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture))
                  .Append(",completion=")
                  .Append(r.Outcome.Completion.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture))
                  .Append(",delayMin=")
                  .Append(DelayMinutes(r.Outcome.Completion, dueBoundForTrace)
                      .ToString("0.####", System.Globalization.CultureInfo.InvariantCulture));
            }

            constraints.TraceNotes.Add(new SolveTraceNote
            {
                Key = actualDemand.LogicalDemandKey,
                ReasonCode = "K06_BATCH_PLAN_CANDIDATES",
                Level = "Information",
                Message = sb.ToString()
            });
        }

        return best!;
    }

    /// <summary>
    /// P1-01：批方案比较（四层目标 + 批数 tiebreak，与 <see cref="SelectBestRoutingCandidate"/> 同序）。
    /// 返回 &lt;0 ⇒ <paramref name="a"/> 更优。
    /// </summary>
    private static int CompareBatchPlans(
        BatchPlanRunOutcome a, ExecutionBatchFormation fa,
        BatchPlanRunOutcome b, ExecutionBatchFormation fb,
        ConstraintContext constraints, LogicalProductionDemand demand,
        BatchPolicyRuleSnapshot? policy)
    {
        // ① 硬约束：全部批落定优于有批落不下
        if (a.BatchFailed != b.BatchFailed)
        {
            return a.BatchFailed ? 1 : -1;
        }

        // 判定期上界：客户 DATE ⇒ 交期日整天算按期（0号位 2026-10-31 v3.0:18）。见 `EffectiveDueJudgementBound`。
        var due = constraints.EffectiveDueJudgementBound(demand);

        // ② 履约：延期短者优先
        var delayA = DelayMinutes(a.Completion, due);
        var delayB = DelayMinutes(b.Completion, due);
        if (delayA != delayB)
        {
            return delayA < delayB ? -1 : 1;
        }

        // ③ 交期：均按期时受 Direction 控制。
        //   P1-01 整改：方向取**各候选批方案实际落定**的方向（`BatchPlanRunOutcome.Direction`），
        //   不再用外部传入的单值套所有候选。两方案方向不同 ⇒ 本层不可比（目标相反）⇒ 判平，
        //   交由 ④ Setup / 批数 裁决 —— 与候选输入顺序无关。
        if (delayA == 0 && a.Completion != b.Completion
            && string.Equals(a.Direction, b.Direction, StringComparison.Ordinal))
        {
            if (string.Equals(a.Direction, "BACKWARD", StringComparison.Ordinal))
            {
                return a.Completion > b.Completion ? -1 : 1;
            }
            return a.Completion < b.Completion ? -1 : 1;
        }

        // ④ 次级：Setup 总量小者优先
        if (a.SetupTotal != b.SetupTotal)
        {
            return a.SetupTotal < b.SetupTotal ? -1 : 1;
        }

        // ── ④.5（R-2，2026-10-12，B-011 / 03 §60 / 01 §单套经济Batch软优化）：**经济软优化**层 ──
        //   03 逐字：「**不得只在候选生成层消费**」（经济软信号）⇒ 经济 `Min/Max/Preferred` 必须**真实进入
        //   目标函数**（04 BP-R2a：交期、Setup、资源窗口等**高优先因素相同**时，越接近经济 Min/Max/Preferred
        //   者应在经济性评分中占优）。
        //   位置：**在 ④ Setup 之后、批数 tiebreak 之前** ——
        //     · BP-R2a 逐字把 **Setup 列为高优先因素**（其「相同」才轮到经济性评分）⇒ 经济**不得**先于 Setup；
        //     · BP-R2b 逐字「不能让经济软参数压过硬约束或高层履约」（= ① 硬约束 / ②③ 交期）⇒ 更不得先于 ①②③；
        //     · 但必须**先于批数 tiebreak**，否则恒被「批数少者优先」吃掉 = 没进目标函数（正是本轮要修的病）。
        //   字典序：先**区间偏离**（越出经济 `[Min, Max]` 的总量），再 **Preferred 偏离**。
        var (rangeA, prefA) = EconomicDeviation(fa, policy);
        var (rangeB, prefB) = EconomicDeviation(fb, policy);
        if (rangeA != rangeB)
        {
            return rangeA < rangeB ? -1 : 1;
        }
        if (prefA != prefB)
        {
            return prefA < prefB ? -1 : 1;
        }

        // ④ 次级：批数少者优先（在制/Setup 更少；与 V1 基线 nMin 同向 ⇒ 无改善时保持基线）
        if (fa.Batches.Count != fb.Batches.Count)
        {
            return fa.Batches.Count < fb.Batches.Count ? -1 : 1;
        }

        return 0;   // 完全等价 ⇒ 调用方保留先出现者（基线在前）
    }

    /// <summary>
    /// R-2（2026-10-12，B-011 / 03 §60 / 01 §单套经济Batch软优化）：批方案相对**经济软区间**的偏离度。
    ///   返回 `(区间偏离总量, Preferred 偏离总量)`，由 <see cref="CompareBatchPlans"/> 按**字典序**消费。
    ///   逐批口径 = <see cref="EconomicDeviationForQty"/>（**同一助手** ⇒ 拆批/合批两侧口径不可漂移）。
    ///   ⚠ **纯软**：只用于**合法**方案之间的排序，**不**参与合法性判定，也**不**产生 `BATCH_POLICY_CONFLICT`。
    /// </summary>
    private static (decimal Range, decimal Preferred) EconomicDeviation(
        ExecutionBatchFormation f, BatchPolicyRuleSnapshot? policy)
    {
        decimal rangeDev = 0m;
        decimal prefDev = 0m;
        foreach (var b in f.Batches)
        {
            var (r, p) = EconomicDeviationForQty(b.NetOutputQty, policy);
            rangeDev += r;
            prefDev += p;
        }

        return (rangeDev, prefDev);
    }

    /// <summary>
    /// R-2（2026-10-14，0号位《再次整改回执正式审核回复》§二 S1-01 第 4 条）：把**两套候选方案各自
    /// 「受影响执行批集合」**的逐批偏离相加。供 <see cref="PreferStageMerge"/> 侧构造
    /// 「独立排程候选 = {锚点批原量, 本需求独立批}」的完整集合偏离。
    /// ⚠ **纯软**：只用于合法候选间排序。
    /// </summary>
    private static (decimal Range, decimal Preferred) AddEconomicDeviation(
        (decimal Range, decimal Preferred) a, (decimal Range, decimal Preferred) b)
        => (a.Range + b.Range, a.Preferred + b.Preferred);

    /// <summary>
    /// R-2（2026-10-14 **二次修正**，0号位《APS V1｜致1号位综合正式审核回复 v1.1》§二.2）：
    /// 两个经济软偏离之**差**。用于把**多锚点**合批候选统一到**同一基线**后再比较。
    ///
    /// 【为什么必须减】旧实现把「合批后批」的**绝对**偏离 `dev(锚量+本批)` 存为擂主分，
    ///   跨锚点两两比较时**标尺不一致** —— 未参与本次合并的其它合法锚批从未进入同一方案基准
    ///   ⇒ 多锚择优可能与「完整受影响执行批集合」口径**相反**（0号位 反例：A=10/B=25/C=10/Pref=30）。
    ///   修法：统一基线 = 「全部既有锚批保持原量 + 本需求独立成批」⇒
    ///     增量 = `dev(锚量+本批) − dev(锚量) − dev(本批)`，基线自身增量为 `(0,0)`。
    ///   ⚠ **纯软**：只用于**合法**候选之间的排序，**不**参与合法性判定。
    /// </summary>
    private static (decimal Range, decimal Preferred) SubEconomicDeviation(
        (decimal Range, decimal Preferred) a, (decimal Range, decimal Preferred) b)
        => (a.Range - b.Range, a.Preferred - b.Preferred);

    /// <summary>
    /// R-2（2026-10-12，B-011 / 03 §60；**2026-10-14 合批侧补齐**）：**单个执行批数量**相对经济软区间的偏离度。
    ///   · 区间偏离：`max(0, Min − qty) + max(0, qty − Max)`；
    ///   · Preferred 偏离：`|qty − Preferred|`（`Preferred` 空 / 非正 ⇒ 0 ⇒ **不比**）。
    ///   与 <see cref="EconomicDeviation"/>（整条批方案逐批求和）**同一口径**；本助手供**合批侧**
    ///   （<see cref="PreferStageMerge"/>）比较「独立排程批」与「合批后批」时复用。
    ///   ⚠ **纯软**：只用于**合法**候选之间的排序，**不**参与合法性判定。
    /// </summary>
    private static (decimal Range, decimal Preferred) EconomicDeviationForQty(
        decimal qty, BatchPolicyRuleSnapshot? policy)
    {
        if (policy is null)
        {
            return (0m, 0m);
        }

        decimal min = policy.MinExecutionBatchQty ?? 0m;
        decimal? max = policy.MaxExecutionBatchQty;
        decimal? pref = policy.PreferredBatchQty is decimal p && p > 0m ? p : null;

        if (min <= 0m && max is null && pref is null)
        {
            return (0m, 0m);
        }

        decimal rangeDev = 0m;
        if (qty < min)
        {
            rangeDev += min - qty;
        }
        if (max is decimal mx && qty > mx)
        {
            rangeDev += qty - mx;
        }

        decimal prefDev = pref is decimal pf ? Math.Abs(qty - pf) : 0m;

        return (rangeDev, prefDev);
    }

    /// <summary>
    /// R-1/R-2（2026-10-12，B-011）：把**最终选中**批方案相对经济软区间的偏离登记到诊断计数。
    /// **纯观测**、不参与任何业务判定；缺策略 / A/B / 无经济区间 ⇒ 不登记。
    /// </summary>
    private static void RecordEconomicBatchDeviation(
        LogicalProductionDemand demand,
        BatchPolicyRuleSnapshot? policy,
        ExecutionBatchFormation formation)
    {
        if (policy is null || demand.IsContinuation || demand.NoSplitMerge)
        {
            return;
        }

        var (rangeDev, prefDev) = EconomicDeviation(formation, policy);
        if (rangeDev <= 0m && prefDev <= 0m)
        {
            return;
        }

        SolverDiagnostics.CountEconomicBatchDeviation(formation.Batches.Count);
    }

    /// <summary>
    /// 在**给定上下文**上排程一个需求的全部工序（Merge 开关分支）。
    /// 抽出本方法供 C桶候选内择优的**试排**与**落定**共用同一段逻辑，保证试排与落定结果一致。
    /// ⚠ 调用方负责传入隔离的 <paramref name="resourceOccupancy"/> / <paramref name="scheduledTasks"/> /
    ///   <paramref name="allocationTaskShare"/>（试排传克隆，落定传真实对象）。
    /// </summary>
    private List<FinalTaskDraft> RunDemandSchedule(
        LogicalProductionDemand demand,
        List<OperationNode> operations,
        RoutingGraph routingGraph,
        string direction,
        ConstraintContext constraints,
        Dictionary<int, List<TimeWindow>> resourceOccupancy,
        List<FinalTaskDraft> scheduledTasks,
        Dictionary<string, List<(string DemandKey, decimal ShareQty)>> allocationTaskShare,
        Dictionary<string, LogicalProductionDemand> demandByKey,
        DateTime planningStart,
        DateTime planningEnd,
        DateTime dynamicMaterialFloor,
        StageOverlapParams stageOverlap,
        bool allowMerge,
        out FinalTaskDraft? mergedIntoTask,   // 2026-10-08 第②刀：Merge **自己上报**合并后的 Task（取代整表 end 比对推断）
        // 2026-10-27 四十一刀：**按需拷贝** —— 单工序 Merge 真发生时，交回「换过那一条」的新表；未发生 ⇒ null。
        //   调用方据此决定是否换表（`RoutingTrialState.WroteTaskTables` 也改取此值），见两处调用点注释。
        out List<FinalTaskDraft>? replacedTaskTable,
        string? batchDraftKey = null,   // P0-01/P0-02：本批归批键（null ⇒ 回落 ExecutionBatchKey(demandKey, 1)）
        bool requireIdentityPreservingMerge = false,   // P1-01：多批需求 ⇒ 只合并到「未归属执行批」的目标 Task
        Dictionary<int, List<TimeWindow>>? occupancyPristine = null,   // 2026-10-08 COW：占用表冻结快照（null ⇒ 自有表）
        DomainSolveRequest? request = null,   // OWN-P0-02：多 Operation Stage 合批的 Batch Policy Max 判定
        Dictionary<string, List<FinalTaskDraft>>? batchGroupsIndex = null,   // 2026-10-19 性能：候选循环外预建的批分组索引（透传）
        CancellationToken cancellationToken = default)   // 2026-10-26 第十二刀：取消令牌（转交 `TryMergeOrSchedule`）
    {
        // 第4轮Merge修复：检测是否可以合并到已有Task
        if (allowMerge)
        {
            // 2026-11-07 W1 候选级诊断（0号位 v3.0 §3.2 伪绿规则①）：
            //   只看到「最终是独立 Task」无法区分「从未尝试合批」与「尝试后失败/落败」。
            //   这里登记尝试 → 命中/未命中，让测试能证明 Merge **真的进过候选**。纯观测，不改判定。
            SolverDiagnostics.CountMergeAttempt();
            var mergedResult = TryMergeOrSchedule(
                demand, operations, routingGraph, direction, constraints,
                resourceOccupancy, scheduledTasks, allocationTaskShare, demandByKey,
                planningStart, planningEnd, dynamicMaterialFloor, stageOverlap,
                out mergedIntoTask, out replacedTaskTable, batchDraftKey,
                requireIdentityPreservingMerge, occupancyPristine, request, batchGroupsIndex,
                cancellationToken);
            // ⚠ 命中判据**只能**是 `mergedIntoTask`：`TryMergeOrSchedule` 在未命中时会**回落正常排程**
            //   并返回非空 Task 列表 ⇒ 用 `mergedResult.Count > 0` 会把「没合并」误记成「命中」
            //   （实测踩过：MergeHits=2，而最终 C 明明有自己的 Task）。
            if (mergedIntoTask is not null)
            {
                SolverDiagnostics.CountMergeHit();
            }
            else
            {
                SolverDiagnostics.CountMergeMiss();
            }
            return mergedResult;
        }

        mergedIntoTask = null;   // 未走 Merge 路径 ⇒ 构造上不可能合并
        replacedTaskTable = null;
        return ScheduleDemandOperations(
            demand, operations, routingGraph, direction, constraints,
            resourceOccupancy, planningStart, planningEnd, dynamicMaterialFloor, stageOverlap, batchDraftKey, occupancyPristine);
    }

    /// <summary>
    /// C桶候选内择优（0号位 2026-10-07 裁决 Q-1/Q-2）——
    /// 按冻结**四层目标**逐层比较，**不新增** Routing 专属加权目标函数（Q-1 明文禁止）。
    ///
    /// 冻结依据：《APS_有限产能排产与滚动90天计划业务说明 v1.7》+《APS_V1_最终全部流程与业务基线 v1.8》——
    ///   ① 硬约束 → ② 履约优先 → ③ 客户承诺/交期目标 → ④ 次级优化（Setup / WIP / 利用率 / 稳定性）。
    ///   「如果存在能满足客户承诺目标的方案，不能为了 Setup 或利用率选择更差履约方案」。
    ///
    /// 比较顺序（可解释的目标顺序，非加权）：
    ///   1) 不可行候选淘汰（Q-1：「先过滤违反硬约束的候选」）；
    ///   2) ② 履约：按期（延期 = 0）优于延期；都延期 ⇒ 延期更短者优先；
    ///   3) ③ 交期：都按期时受该 Execution Batch 的 **Direction** 控制（Q-1 定死的表）——
    ///        FORWARD    → 更早可行完成优先；
    ///        BACKWARD   → 在不延期前提下更靠近 RequiredAvailableTime / Due（避免过早生产）；
    ///        MIXED      → 沿用现有求解结果比较（取更早完成，稳定）；
    ///        P1-01 整改：`Direction` 取**每条候选自己的**（`trials[i].Direction`；`AUTO` 已在试排前按该
    ///          路径自身工序解析）。两候选方向**不同** ⇒ 本层判平（各自目标相反，硬比即外推），
    ///          由 ④/⑤ 裁决 ⇒ **结果与候选输入顺序无关**。
    ///   4) ④ 次级：Setup 总量小者优先；
    ///   5) 确定性 tiebreak：(RouteCode, PathId) 序。
    ///
    /// ⚠ PreferredResource 只进次级优化、**不得反压履约**（Q-1 明文）。V1 把它放在既有 Phase2 排程内部
    ///   消费（资源连续性软偏好），候选比较层不再额外加权 —— 否则即等于新增 Routing 专属加权目标。
    /// </summary>
    /// <returns>选中候选下标；全部不可行时返回 -1。</returns>
    private static int SelectBestRoutingCandidate(
        List<(RoutePathKey Key, bool Feasible, DateTime Completion, decimal SetupMinutes, string Direction)> trials,
        LogicalProductionDemand demand,
        ConstraintContext constraints)
    {
        // 判定期上界：客户 DATE ⇒ 交期日整天算按期（0号位 2026-10-31 v3.0:18）。见 `EffectiveDueJudgementBound`。
        var due = constraints.EffectiveDueJudgementBound(demand);

        static int Compare(
            (RoutePathKey Key, bool Feasible, DateTime Completion, decimal SetupMinutes, string Direction) a,
            (RoutePathKey Key, bool Feasible, DateTime Completion, decimal SetupMinutes, string Direction) b,
            DateTime due)
        {
            // ① 可行优于不可行
            if (a.Feasible != b.Feasible)
            {
                return a.Feasible ? -1 : 1;
            }

            // ② 履约：延期短者优先（按期 = 0）—— 与方向无关（真实业务量：延期分钟数）
            var delayA = DelayMinutes(a.Completion, due);
            var delayB = DelayMinutes(b.Completion, due);
            if (delayA != delayB)
            {
                return delayA < delayB ? -1 : 1;
            }

            // ③ 交期：均按期时受 **Direction** 控制。
            //   P1-01 整改：方向是**每条候选自己的**（AUTO 下随该路径 lead 而不同）。
            //   两候选方向**不同** ⇒ 本层**不可比** —— 各自的目标函数相反（BACKWARD 要「更靠近 Due」，
            //   FORWARD 要「更早」），硬比即等于拿一方的方向外推另一方（正是复审所指的缺陷）
            //   ⇒ 判平，交由 ④ Setup / ⑤ 确定性 (RouteCode, PathId) 序裁决，**与输入顺序无关**。
            if (delayA == 0 && a.Completion != b.Completion
                && string.Equals(a.Direction, b.Direction, StringComparison.Ordinal))
            {
                if (string.Equals(a.Direction, "BACKWARD", StringComparison.Ordinal))
                {
                    // 倒排：不延期前提下更靠近 Due（避免过早生产）⇒ 完成更晚者优先（两者均 ≤ Due）
                    return a.Completion > b.Completion ? -1 : 1;
                }

                // FORWARD / MIXED：更早可行完成优先
                return a.Completion < b.Completion ? -1 : 1;
            }

            // ④ 次级：Setup 总量小者优先
            if (a.SetupMinutes != b.SetupMinutes)
            {
                return a.SetupMinutes < b.SetupMinutes ? -1 : 1;
            }

            // ⑤ 确定性 tiebreak：(RouteCode, PathId) 序
            var rc = string.CompareOrdinal(a.Key.RouteCode, b.Key.RouteCode);
            return rc != 0 ? rc : a.Key.PathId.CompareTo(b.Key.PathId);
        }

        var best = -1;
        for (int i = 0; i < trials.Count; i++)
        {
            if (!trials[i].Feasible)
            {
                continue;
            }

            if (best < 0 || Compare(trials[i], trials[best], due) < 0)
            {
                best = i;
            }
        }

        return best;
    }

    /// <summary>
    /// P1-01（0号位 2026-10-09《APS_V1_2_20261009.md》§三 P1-01）：按**该候选/该批自己的工序**解析实际 Direction。
    ///
    /// · 非 `AUTO`（FORWARD / BACKWARD / MIXED）⇒ **原样返回**（零回归：显式策略方向不因候选而异）。
    /// · `AUTO` ⇒ 用**本候选的工序集**跑 <see cref="SchedulingDirectionResolver"/>（其 Slack 判据依赖
    ///   该路径的**总标准工时**）⇒ 每条候选的方向与其实际工序一致，不再由「任意第一 Path」外推全路由。
    /// · 无工序（`ops` 空）⇒ 无从估算 lead ⇒ 原样返回（调用方按不可行候选处理）。
    /// </summary>
    private static string ResolveDirectionForOps(
        string strategyDirection,
        LogicalProductionDemand demand,
        IReadOnlyList<OperationNode> ops,
        ConstraintContext constraints,
        DateTime planningStart,
        DateTime dynamicMaterialFloor)
    {
        if (strategyDirection != SchedulingDirectionResolver.Auto || ops.Count == 0)
        {
            return strategyDirection;
        }

        return SchedulingDirectionResolver.Resolve(
            demand, ops, constraints, planningStart, dynamicMaterialFloor, demandGoal: demand.DemandGoal).Direction;
    }

    /// <summary>延期分钟数（0 = 按期）。Merge 无新完成时间 / 无交期 ⇒ 视为按期。</summary>
    private static long DelayMinutes(DateTime completion, DateTime due)
    {
        if (completion == DateTime.MinValue || due == DateTime.MaxValue)
        {
            return 0;
        }

        var minutes = (long)(completion - due).TotalMinutes;
        return minutes > 0 ? minutes : 0;
    }

    /// <summary>
    /// 资源占用**试排隔离副本**（copy-on-write）。
    ///
    /// ── 2026-10-08 性能（0号位《未命名的Markdown文件 (2)(1).md》§7.1/§7.2 + §十 允许的「增量 Delta /
    ///    Copy-on-write」）──
    /// 旧实现**每次** `source.ToDictionary(kv => kv.Key, kv => new List&lt;TimeWindow&gt;(kv.Value))`
    /// ⇒ 每次克隆都为**每一个资源**分配并复制完整占用窗列表。实测 42,261 Task 场景本方法被调用 **94,940 次**，
    /// 8,000 目标档下累计 **4,585 ms（ΣPhase 21.8%）**，并贡献约 **11.7 GB / 20.5 GB** 的全部托管分配
    /// ⇒ 直接推高 Gen2 GC（该档实测 **596 次 Gen2**）。这是「速度慢」单项最大的来源。
    ///
    /// 新实现：**一层浅拷 + 直接引用源表当快照**，占用窗列表本体**暂共享**；
    /// 谁真被写、谁才在写入前深拷**该**资源那一份（见 <see cref="EnsureOwned"/>）。
    /// 单条需求试排最多命中其工序合格资源（本例 ≤3），资源数 200 ⇒ 单次克隆的列表复制量降到约 1/66。
    ///
    /// ── 2026-10-26 第二十七刀：**`pristine` 直接别名 `source`，不再复制第二张表** ──
    /// 改前是 `new Dictionary&lt;int, List&lt;TimeWindow&gt;&gt;(source)` **两份**，各 O(资源数)
    /// ⇒ 单次克隆成本 = 2 × 资源数 个条目拷贝，而克隆次数与资源数**无关**
    /// ⇒ 总成本随资源数线性上涨。实测（Task 数钉死 10,000，只改资源数）：
    ///   资源 2,000 / 10,000 / 20,000 ⇒ 10.8 s / 23.2 s / 39.8 s，而 `CloneOccupancy` 次数
    ///   52,322 / 52,855 / 52,855 **基本不动**、内层找槽甚至从 67 万降到 44 万
    ///   ⇒ 耗时涨幅**全在这一项**。拟合「每多 1,000 资源 +1.66 ms」，2,000 档验证点预测 9.9 s / 实测 10.8 s。
    /// 本刀去掉两份里的**一份**，该项减半。
    ///
    /// **为什么别名是安全的（不是「应该没问题」，是可核的）**：
    ///   1. `pristine` 全仓**只被读**：仅 `EnsureOwnedCore` 里的 `TryGetValue` + `ReferenceEquals`，
    ///      没有任何写入 / 遍历 / 存字段（`grep -n "pristine" LPS.APS.Scheduling/Solvers/*.cs` 逐条核过）。
    ///   2. 快照要保证的是「**克隆那一刻**各资源列表的引用」。而 `source` 在**整个试排循环内不被改写**
    ///      （`PhaseTwoInitialScheduler.cs:1072` 原注释即此口径；唯一改写点是候选落定后的
    ///      `resourceOccupancy.Clear()` + 整表换回，见 `:1996`，那时本轮克隆已全部结束、不再读快照）。
    ///   3. 故「克隆那一刻的 source」与「复制出来的那份内容」**逐键逐引用相同**，比对结果不变
    ///      ⇒ COW 决策点一个不差，结果逐位相同。
    ///
    /// **语义零变化（构造上安全）**：两侧写入前都比对 `ReferenceEquals(working[rid], pristine[rid])`
    /// —— 相等才拷贝。源表在试排期间不被改写，故「克隆视图」与「源视图」在任何写入顺序下都不会互相污染
    /// （这正是旧实现深拷所保证的不变式，现改为按需支付）。
    /// </summary>
    private static Dictionary<int, List<TimeWindow>> CloneOccupancy(
        Dictionary<int, List<TimeWindow>> source,
        out Dictionary<int, List<TimeWindow>> pristine)
    {
        // 性能计数（0号位 2026-10-08《未命名的Markdown文件 (2)(1).md》§九「CloneOccupancy 次数」）。
        SolverDiagnostics.CountCloneOccupancy();
        // 2026-10-27 形状探针：本方法体只有一句 `new Dictionary(source)` ⇒ 696 µs/次 只可能来自**键数很大**。
        //   量出来才能决定是「减小拷贝」还是「根本别拷」（两者改法相反）。纯观测。
        SolverDiagnostics.CountCloneOccupancyKeyShape(source.Count);
        long sw = SolverDiagnostics.HotspotStart();

        // ── 2026-11-11 B-01 第三刀：**已回退**（连同落定侧的「只回灌 Touched」一起）──
        //   曾改为 `new TrialOccupancy(source)` 以便记录 COW 脱钩键，但落定侧只回灌 `Touched`
        //   会漏掉「试排期间新增、真表原本没有」的资源键（`EnsureOwnedCore` 对新键不记录）
        //   ⇒ 4 个多批/Merge 用例变红。已恢复原浅拷，语义与提交前逐字一致。
        var working = new Dictionary<int, List<TimeWindow>>(source);    // 浅拷：O(资源数)
        // 冻结快照 = 源表本身（不再复制第二份 O(资源数) 的表）。安全性见方法注释第 1~3 条。
        pristine = source;

        SolverDiagnostics.HotspotEnd(sw, SolverDiagnostics.Hotspot.CloneOccupancy);
        return working;
    }

    /// <summary>
    /// 写入前确保 `working[resourceId]` 是**本实例独占**的列表（copy-on-write）。
    /// `pristine == null` ⇒ 该表是本实例自有（非克隆），直接原地写。
    /// 否则该 list 若仍与冻结快照共享 ⇒ 先深拷一份再写（原表与快照均不受影响）。
    /// </summary>
    private static void EnsureOwned(
        Dictionary<int, List<TimeWindow>> working,
        Dictionary<int, List<TimeWindow>>? pristine,
        int resourceId)
        => _ = EnsureOwnedCore(working, pristine, resourceId);

    /// <summary>
    /// `EnsureOwned` 的本体：返回**本次是否真的做了 COW 深拷**（`true` ⇒ 拷了一份整条资源列表）。
    /// 2026-10-20 六次定位：只为量「拷贝份数 / 被拷列表长度」，不改变任何判定。
    /// </summary>
    private static bool EnsureOwnedCore(
        Dictionary<int, List<TimeWindow>> working,
        Dictionary<int, List<TimeWindow>>? pristine,
        int resourceId)
    {
        if (pristine is null) return false;
        if (!working.TryGetValue(resourceId, out var list)) return false;     // 新键：本就本实例独占
        if (pristine.TryGetValue(resourceId, out var original) && ReferenceEquals(list, original))
        {
            long swCopyReal = SolverDiagnostics.HotspotStart();
            working[resourceId] = new List<TimeWindow>(original);
            SolverDiagnostics.HotspotEnd(swCopyReal, SolverDiagnostics.Hotspot.OccCopyReal);
            // 2026-10-27 三十五刀：本次试排真正脱钩的资源键 —— 共享表就是靠这份记录做 O(k) 还原。
            //   只在本分支记：这里是「该键的列表从此不再与源表同引用」的唯一时刻，
            //   同一键后续写入走的是已独占列表，不会再进这里 ⇒ 天然去重。
            if (working is TrialOccupancy trial) trial.NoteTouched(resourceId);
            return true;
        }

        return false;
    }

    /// <summary>
    /// 占用表**有序插入**（2026-10-08 SlotSearch 索引化）。
    /// ── 为什么 ──
    /// 读取端 <see cref="FindFirstAvailableSlot"/> / <see cref="HasConflict"/> 旧实现**每次调用**都要从头扫全表
    /// （前者还先扫一遍确认「表是否有序」）。实测 42,261 Task 档该调用族共 **4,682,936 次**，
    /// 占该档 ΣPhase 的 **36.6%（8k）/ 65%（20k）**，是当前最大单项。
    /// 维持「列表按 `Start` 升序」不变式后，读取端可**二分跳段**，免掉那两趟 O(W)。
    /// ── 代价取舍 ──
    /// 有序插入的 `List.Insert` 是 O(W) 搬移；把成本从**读**（4.68M 次）挪到**写**（约 4 万次），
    /// 且正排天然追加在末尾 ⇒ 二分定位到 `Count` ⇒ `Insert` 退化为 O(1) 追加。
    /// ── 不变式与前提（读取端的正确性依赖它们）──
    /// ① 该资源列表按 `Start` 升序 —— 由本方法保证，且 **Phase2 所有写入点都经本方法**
    ///    （初始构建 / 正排 / 倒排 / Merge 追加）。
    /// ② 该资源上的窗**互不重叠**（⇒ `End` 随 `Start` 非降）—— 由「找槽只在空档落位」
    ///    与「Merge 先冲突检查再改写」保证；读取端据此才敢整体跳过某段前缀。
    /// ⚠ Phase4 自建占用表、自用其 slot finder，**不在本变更范围**（其占比仅 3.5%）。
    /// ── 2026-10-10 V1_3 F-01 整改（0号位 裁决 F-01）──
    /// 「有序插入」意味着**新窗可能落在列表中间**（倒排 / 合批落定即如此），因此**按数量截尾的回滚是错的**。
    /// 本方法新增可选 <paramref name="insertLog"/>：每次成功插入后登记 `(资源, 窗)` **身份**，
    /// 供 <see cref="RollbackInsertedOccupancyWindows"/> **按身份**精确撤销（见其注释）。
    /// </summary>
    internal static void AddOccupancyWindow(
        Dictionary<int, List<TimeWindow>> occupancy,
        Dictionary<int, List<TimeWindow>>? pristine,
        int resourceId,
        TimeWindow window,
        List<(int ResourceId, TimeWindow Window)>? insertLog = null)
    {
        // 2026-10-20 七次定位：占用表**写入**总成本（含 `EnsureOwned` 的 COW 深拷 + 二分 + `List.Insert` 搬移）。
        //   正排天然追加到末尾 ⇒ O(1)；**倒排从头部插入** ⇒ 每次 `Insert` 搬整条列表（16k 档约 541 窗 × 16 B）。
        //   纯观测，不改变任何判定。
        long swOccInsert = SolverDiagnostics.HotspotStart();

        // 2026-10-20 十次定位：COW 深拷 与 二分+搬移 分开量。
        long swOccCopy = SolverDiagnostics.HotspotStart();
        EnsureOwned(occupancy, pristine, resourceId);
        SolverDiagnostics.HotspotEnd(swOccCopy, SolverDiagnostics.Hotspot.OccCopy);

        long swOccPos = SolverDiagnostics.HotspotStart();
        // 2026-11-26（0号位 v1.7 §4 P0-3）：该资源**未被预置**进占用表时（有资格+有日历、
        //   但不在 `Resources` 里）懒建一条空表 —— 否则 `occupancy[resourceId]` 抛
        //   `KeyNotFoundException` 打挂整轮。空表语义 = 尚无已占窗，不改变任何判定。
        if (!occupancy.TryGetValue(resourceId, out var list))
        {
            list = new List<TimeWindow>();
            occupancy[resourceId] = list;
        }
        int lo = 0, hi = list.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            var w = list[mid];
            if (w.Start < window.Start || (w.Start == window.Start && w.End <= window.End)) lo = mid + 1;
            else hi = mid;
        }
        list.Insert(lo, window);

        // F-01：登记插入**身份**（不是位置、不是数量）——回滚只认这一条，绝不截尾。
        insertLog?.Add((resourceId, window));
        SolverDiagnostics.HotspotEnd(swOccPos, SolverDiagnostics.Hotspot.OccInsertPos);
        SolverDiagnostics.HotspotEnd(swOccInsert, SolverDiagnostics.Hotspot.OccInsert);
    }

    /// <summary>
    /// 2026-10-19 性能整改：在**按 `(Start, End)` 升序**的占用窗列表里二分定位 <paramref name="target"/>。
    ///
    /// 比较器与 <see cref="AddOccupancyWindow"/> 的插入定位**同源**（`(Start, End)` 字典序），
    ///   返回**首个**完全相等的位置；不存在 ⇒ `-1`（调用方回落线性 `FindIndex`）。
    ///
    /// ⚠ 只认「`windows[lo]` 逐字等于 `target`」这一个证据。不变式（`AddOccupancyWindow` 二分插入 /
    ///   `:2981` 明文注释：按 `Start` 升序且窗互不重叠）保证同资源内 `(Start, End)` **唯一**
    ///   ⇒ 命中位置与 `FindIndex` 的首个匹配位置**必然相同**，摘除语义逐字不变。
    ///   若某处破坏了有序不变式 ⇒ 本方法返回 `-1` ⇒ 调用方**退回原线性路径**，仍然逐字正确。
    /// </summary>
    private static int FindOccupancyWindowIndex(List<TimeWindow> windows, TimeWindow target)
    {
        int lo = 0, hi = windows.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            var w = windows[mid];
            if (w.Start < target.Start || (w.Start == target.Start && w.End < target.End)) lo = mid + 1;
            else hi = mid;
        }

        return lo < windows.Count && windows[lo].Start == target.Start && windows[lo].End == target.End
            ? lo
            : -1;
    }

    /// <summary>
    /// 合批份额**浅拷**（候选试排隔离用）。
    ///
    //// <summary>
    /// 2026-11-07 v5.0 A3：候选**工序序列指纹**。
    ///   【用途】只回答一个问题：同一需求的两条 Routing 候选，是否**工序序列逐字相同**。
    ///     相同 ⇒ 在「占用基线 / 前置承接 / Setup 邻居 / 批身份 / 目标」也相同的条件下，
    ///     两次完整试排的结果必然相同 ⇒ 这是**记忆化的上界**。
    ///     ⚠ 这只是**必要条件**，不是充分条件；真实可省的量只会更小，不会更大。
    ///   【为什么不用对象引用】两条候选来自不同 Path 的图，对象不复用；
    ///     指纹取「Stage / 工序码 / 部门 / 标准工时 / 规划模式」——这五项决定下游排程输入。
    ///   【成本】每条 (需求 × Path) 只算一次（不是每次试排），可忽略。
    ///   纯观测，不参与任何业务判定。
    /// </summary>
    private static string OpSequenceSignature(List<OperationNode> ops)
    {
        if (ops.Count == 0) return string.Empty;

        var sb = new System.Text.StringBuilder(ops.Count * 28);
        foreach (var op in ops)
        {
            sb.Append(op.StageCode ?? "-").Append('/')
              .Append(op.OperationCode).Append('/')
              .Append(op.ProductionDepartmentId).Append('/')
              .Append(op.StandardDuration.ToString("F4", System.Globalization.CultureInfo.InvariantCulture)).Append('/')
              .Append(op.OperationPlanningMode).Append('|');
        }

        return sb.ToString();
    }

    // ── 2026-10-19 性能整改：由「深拷」改为「浅拷 + 写时换槽」 ──
    /// 【为什么】旧写法 `source.ToDictionary(kv => kv.Key, kv => new List&lt;&gt;(kv.Value))` 对**每个条目**
    ///   都 `new List&lt;&gt;` 一次。实测（`正式基准_规模扫描_热点定位`，FinalTask=11,124 / resources=16）：
    ///   本方法被调用 **115,521** 次、份额表约 **7,400** 条 ⇒ 约 **8.5 亿次 `List` 分配**，
    ///   累计托管分配 **61,324 MB**（全 Run 分配量的约 83%），`GC 暂停总时长` 实测 **7,408 ms = ΣPhase 的 15.5%**。
    /// 【为什么浅拷是**等价**的】份额表在隔离副本上的**全部写入都是「换槽位」**，没有一处原地改 list：
    ///   · `TryMergeDemandIntoStageBatch` 收尾 `allocationTaskShare[fid] = new List&lt;&gt;(shareList)`（逐 Task 换新表）；
    ///   · `TryMergeDemandIntoTask` 追加份额（**原为 `dict[fid].Add(...)` 原地改**，已同步改为换新表，见该处）；
    ///   · `RestoreStageBatchSnapshot` 回滚 `allocationTaskShare[fid] = shares`（换回原表）；
    ///   · 摘除段 `allocationTaskShare.Remove(fid)`（只动字典，不动 list）。
    ///   ⇒ 未写过的条目与父表**共享同一个 list 对象**，而**没有任何代码会原地改它** ⇒ 读到的内容逐字相同。
    /// 【收益】单次分配由 O(条目数 × 每表一次 List) 降为 O(条目数 × 一个 Entry) ⇒ 分配量降约 **3 个数量级**。
    /// </summary>
    private static Dictionary<string, List<(string DemandKey, decimal ShareQty)>> CloneShares(
        Dictionary<string, List<(string DemandKey, decimal ShareQty)>> source)
    {
        // 性能计数（§九「Clone 次数」族）：份额表重建为 O(N) 字典操作，是候选试排隔离的成本之一。
        SolverDiagnostics.CountCloneShares();
        long sw = SolverDiagnostics.HotspotStart();
        var result = new Dictionary<string, List<(string DemandKey, decimal ShareQty)>>(source);
        SolverDiagnostics.HotspotEnd(sw, SolverDiagnostics.Hotspot.CloneShares);
        return result;
    }

    // ── 2026-10-20 十六刀：锚点擂台**不再整表克隆份额表**，改「就地写 + 撤销日志」──
    //   【为什么】`CloneShares` 浅拷后单次成本 = O(份额表条目数)（字典 Entry ≈ 28 B/条）。
    //     40k 标定点（FinalTask=54,825 / resources=80，份额表 18,468 条）实测：
    //       `CloneShares` 调用 **1,082,158** 次 × 25.20 µs = **27,272 ms（6.7%）**，
    //       单次约 **520 KB** 分配 ⇒ 累计 **约 480 GB**，占全 Run 分配量 498,236 MB 的 **96%**；
    //       由此催出的 `GC暂停总时长` 是 **40,568 ms（ΣPhase 的 10.0%）**。
    //     而这 108 万次克隆里 **891k 次来自锚点擂台**（`:5339`，每个锚点一份），
    //     克隆出来的表**在锚点结尾整份丢弃**（`:5509` 还原时间线、胜者事后按 `bestMergeCombinedTasks`
    //     重跑落定）⇒ 克隆本身就是纯浪费，只要把试排期间写进去的那几条改回来即可。
    //   【为什么「撤销」是**等价**的】份额表的全部写入都是**键级换槽**（全仓 grep 只有 4 处真写入：
    //     `:6706` 换新表 / `:6913` 摘除键 / `:7039` 逐 Task 换新表 / `:7069` 回滚换回），
    //     **没有任何一处原地改 list** ⇒ 记录「该键原来的值（或原本不存在）」就能逐字还原。
    //     未写到的键自始至终没被碰过，与克隆副本里「共享同一个 list 但没人改」读到的内容逐字相同。
    //   【开关】只有 `_shareUndoTarget` 指向的那张表（= 擂台拿到的真实表）才记日志；
    //     真实落定路径（`:3611` 以真实表调用）与其它克隆副本上 `_shareUndoTarget` 不匹配 ⇒ 日志函数退化为直写，行为不变。
    //   ⚠ 擂台内**不**留任何跨锚点的写入（每个锚点结束即按 mark 回滚到进入前的状态）。

    /// <summary>2026-10-20 十六刀：份额表撤销日志（仅在 <see cref="_shareUndoTarget"/> 被设置时登记）。</summary>
    private readonly List<(string Key, bool Existed, List<(string DemandKey, decimal ShareQty)>? Previous)>
        _shareUndo = new();

    /// <summary>
    /// 2026-11-07 v5.0 A1：被日志跟踪的份额表实例**栈**（空 = 不跟踪）。
    ///   【为什么从单值改成栈】旧实现是单个字段 ⇒ 嵌套使用会互相顶掉：
    ///     外层（候选试排）开始跟踪真表后，内层（锚点擂台）再 `BeginShareUndo` 会把外层顶掉，
    ///     内层回滚末尾的 `= null` 又让外层**从此不再记账** ⇒ 外层回滚时漏还原且不报错。
    ///     改成栈后**取栈顶**（= 最内层）判定是否记账，与旧单值语义在「只有一层」时**逐位相同**；
    ///     出栈条件与旧实现一致（只在日志回退到空时清栈）。
    ///   纯记录结构，**不改任何业务判定**。
    /// </summary>
    private readonly Stack<Dictionary<string, List<(string DemandKey, decimal ShareQty)>>> _shareUndoTargets = new();

    /// <summary>当前是否由**最内层**日志帧跟踪 <paramref name="table"/>（旧单值语义的等价写法）。</summary>
    private bool IsShareUndoTarget(
        Dictionary<string, List<(string DemandKey, decimal ShareQty)>> table)
        => _shareUndoTargets.Count > 0 && ReferenceEquals(_shareUndoTargets.Peek(), table);

    /// <summary>2026-10-20 十六刀：开启份额撤销日志，返回当前日志水位（供 <see cref="RollbackShareUndo"/> 用）。</summary>
    private int BeginShareUndo(Dictionary<string, List<(string DemandKey, decimal ShareQty)>> table)
    {
        _shareUndoTargets.Push(table);
        return _shareUndo.Count;
    }

    /// <summary>2026-10-20 十六刀：按水位**逆序**撤销本段全部份额写入，把表还原到 <see cref="BeginShareUndo"/> 之前。</summary>
    private void RollbackShareUndo(
        Dictionary<string, List<(string DemandKey, decimal ShareQty)>> table,
        int mark)
    {
        for (int i = _shareUndo.Count - 1; i >= mark; i--)
        {
            var (key, existed, previous) = _shareUndo[i];
            if (existed)
            {
                table[key] = previous!;
            }
            else
            {
                table.Remove(key);
            }
        }

        _shareUndo.RemoveRange(mark, _shareUndo.Count - mark);
        if (_shareUndo.Count == 0)
        {
            // 与旧实现等价：日志退到空 ⇒ 不再跟踪任何表。
            _shareUndoTargets.Clear();
        }
        else if (IsShareUndoTarget(table))
        {
            // 本帧已回滚完，退出最内层；外层帧（若有）继续记账。
            _shareUndoTargets.Pop();
        }
    }

    /// <summary>2026-10-20 十六刀：份额表换槽（等价于 `table[key] = value`，被跟踪时先记旧值）。</summary>
    private void ShareSet(
        Dictionary<string, List<(string DemandKey, decimal ShareQty)>> table,
        string key,
        List<(string DemandKey, decimal ShareQty)> value)
    {
        if (IsShareUndoTarget(table))
        {
            _shareUndo.Add((key, table.TryGetValue(key, out var previous), previous));
        }

        table[key] = value;
    }

    /// <summary>2026-10-20 十六刀：份额表摘键（等价于 `table.Remove(key)`，被跟踪时先记旧值）。</summary>
    private void ShareRemove(
        Dictionary<string, List<(string DemandKey, decimal ShareQty)>> table,
        string key)
    {
        if (IsShareUndoTarget(table))
        {
            _shareUndo.Add((key, table.TryGetValue(key, out var previous), previous));
        }

        table.Remove(key);
    }

    /// <summary>
    /// 排程单个需求的所有工序
    /// 文档：§八 Forward/Backward/Mixed
    /// </summary>
    /// <remarks>
    /// 2026-10-19：本方法**只作热点计时包装**，实体在 <see cref="ScheduleDemandOperationsCore"/>。
    ///   目的 = 量化 `DemandSchedule` 热点里最大的**未埋点**段：实测 2026-10-19 基准
    ///   （resources=16 / FinalTask=11,124）`DemandSchedule` 36,049 ms 里已埋点子项合计仅 4,839 ms
    ///   ⇒ **87% 未定位**。包装后可见本方法自身的完整耗时。
    /// </remarks>
    private List<FinalTaskDraft> ScheduleDemandOperations(
        LogicalProductionDemand demand,
        List<OperationNode> operations,
        RoutingGraph routingGraph,
        string direction,
        ConstraintContext constraints,
        Dictionary<int, List<TimeWindow>> resourceOccupancy,
        DateTime planningStart,
        DateTime planningEnd,
        DateTime dynamicMaterialFloor,
        StageOverlapParams stageOverlap,
        string? batchDraftKey = null,
        Dictionary<int, List<TimeWindow>>? occupancyPristine = null,
        List<(int ResourceId, TimeWindow Window)>? occupancyInsertLog = null)
    {
        long sw = SolverDiagnostics.HotspotStart();
        try
        {
            return ScheduleDemandOperationsCore(
                demand, operations, routingGraph, direction, constraints, resourceOccupancy,
                planningStart, planningEnd, dynamicMaterialFloor, stageOverlap,
                batchDraftKey, occupancyPristine, occupancyInsertLog);
        }
        finally
        {
            SolverDiagnostics.HotspotEnd(sw, SolverDiagnostics.Hotspot.ScheduleDemandOps);
        }
    }

    private List<FinalTaskDraft> ScheduleDemandOperationsCore(
        LogicalProductionDemand demand,
        List<OperationNode> operations,
        RoutingGraph routingGraph,
        string direction,
        ConstraintContext constraints,
        Dictionary<int, List<TimeWindow>> resourceOccupancy,
        DateTime planningStart,
        DateTime planningEnd,
        DateTime dynamicMaterialFloor,
        StageOverlapParams stageOverlap,
        string? batchDraftKey = null,
        Dictionary<int, List<TimeWindow>>? occupancyPristine = null,   // 2026-10-08 COW：透传给写占用表的工序
        List<(int ResourceId, TimeWindow Window)>? occupancyInsertLog = null)   // 2026-10-10 V1_3 F-01：插入身份日志（透传给写占用表的工序）
    {
        var tasks = new List<FinalTaskDraft>();

        // 根据排程方向选择策略
        // 冻结口径：
        //   · 规则清单 v1.5 **B-004**：「Direction 支持 AUTO/FORWARD/BACKWARD/MIXED；OrderType 不得直接决定 Direction」
        //     ⇒ `AUTO` 是**正式冻结取值**，必须显式承载，不再由 `else` 隐式兜底。
        //   · 规则清单 v1.5 **B-005**：Direction 由 DemandGoal / RequiredAvailableTime / Slack / Material /
        //     Resource / Execution / Firm-Frozen-Lock 等上下文综合决定，Owner = 1号位。
        //   · 业务基线 v1.8 §Demand Goal、Batch、Direction、Routing：同义（不得由 OrderType 硬映射）。
        //
        // ── 2026-10-08 复审 P1-DIR-01 整改（0号位《未命名的Markdown文件 (2)(1).md》§三 / §十四 第二优先级）──
        //   **撤销**「`AUTO` 与 `MIXED` 行为等价（沿用 0号位 2026-10-07 Q-1）」的实现 —— 0号位 明判：
        //   「`AUTO == MIXED` 不能再作为最终 V1 实现」，此项关闭前 1号位 不能通过 V1 完整性验收。
        //   `AUTO` 现改为**按本需求/本执行批自身上下文正式自决**（见 <see cref="SchedulingDirectionResolver"/>）：
        //     Firm/Frozen/Lock + Execution 连续性 + Material 下界 + RequiredAvailableTime/Slack + Resource
        //     （+ DemandGoal，**取值**缺失时登记缺口）⇒ FORWARD / BACKWARD / MIXED 三者之一。
        //   调用点位置正确性：P0-01 链规定「每个 Batch 分别进行 Direction + RoutingCandidate + Resource +
        //     Calendar + Setup 联合求解」⇒ 本方法**逐需求逐批**被调用，正是 `ResolveDirection(demand / executionBatch, context)`。
        //   ✅ `demandGoal: demand.DemandGoal`（R-5 接线，2026-10-13）：冻结侧 `DemandGoal`（P-006 两值）
        //     载体 `LogicalProductionDemand.DemandGoal` 已于 2026-10-12 落地（**正是 1号位 点名的字段**），
        //     2号位 已在 Pegging 侧原样传播（`PeggingOrchestrator.cs:2842` / `:2886`）。
        //     ✅ **2026-10-13 就地更正：取值链已投产**（2号位 `PeggingOrchestrator.FillDemandGoalsAsync`，`:250` 调用）
        //     ⇒ 本处**不再是空跑**：客户承诺走 `CUSTOMER_COMMITMENT`（反向／交期驱动）、P 行走
        //     `INVENTORY_REPLENISHMENT`（正向）⇒ **Direction 自决结果自此可能由 FORWARD 变 BACKWARD**。
        //     仍缺值时由 Resolver 记 `DEMAND_GOAL_ABSENT`（**不猜、不自造字段**）—— 此时为**个案缺口**
        //     （跨厂 SH 未落地 / 血缘无法唯一确定），非系统性缺口。
        //   `MIXED` 保持字面语义不变（0号位 §三：可作为人工/策略明确模式继续保留）。
        //
        // ── P1-01（0号位 2026-10-09 第三轮复审 §二）：本分支现为**防御性兜底**，生产路径**不再经过** ──
        //   复审判词：AUTO 只在「排程执行时」本地解析，与批/路由候选评分所用方向**不一致**。
        //   整改后，AUTO 已在调用方（`Schedule`，本需求进入批/路由择优之前）**一次性**解析为具体方向，
        //   并经 `SelectBestBatchPlan` / `RunBatchPlan` **同一 `resolvedDirection`** 传入本方法
        //   ⇒ 正常情况下本处 `direction` **恒不为 `AUTO`**。
        //   保留本分支仅为「万一有旁路调用直接传 AUTO」时行为不退化（仍按 B-005 自决，绝不回到 AUTO==MIXED）。
        if (direction == SchedulingDirectionResolver.Auto)
        {
            direction = SchedulingDirectionResolver.Resolve(
                demand, operations, constraints, planningStart, dynamicMaterialFloor,
                demandGoal: demand.DemandGoal).Direction;
        }

        // 2026-10-20 七次定位：`ScheduleDemandOperationsCore` 内部 25% 的黑盒，按方向拆两刀。纯观测。
        long swDir;
        if (direction == "BACKWARD")
        {
            swDir = SolverDiagnostics.HotspotStart();
            // 倒排延后救援（0号位 裁决 v1.2 §4，2026-12-16）：
            //   纯资源链 —— 原 ScheduleBackward 逐字不变；硬下界晚于交期致倒排失败时由 Phase4 既有正排救援兜底
            //     （输出真实延期日期而非仅因迟交转 U；批方向登记 / 量下界 / Setup 邻接口径全部保持）。
            //   含非资源工序（UNCONSTRAINED/WAIT_ONLY）的链 —— Phase4 资源切换对非资源工序无合格资源会
            //     P4_RES_NO_SLOT 整链救不回（实测反例）；故复用 MIXED 的隔离+回滚原语 RunBackwardThenForwardOnIsolation
            //     在 P2 对**同一完整合法链**正排救援：倒排成功原样返回（原正常倒排不变），失败才正排，
            //     保留非资源标准时间/固定等待语义（CreateNonResourceTask：PRODUCTION、ResourceId=NULL、WAIT_ONLY ×1，
            //     不改 ELAPSED）；真实缺料/无资格/无窗 ⇒ 正排同样失败 ⇒ 仍 U。锁定锚点经自决恒为 FORWARD，不进本分支。
            if (operations.Any(o => IsNonResourceMode(o.OperationPlanningMode)))
            {
                tasks = RunBackwardThenForwardOnIsolation(demand, operations, routingGraph, constraints, resourceOccupancy, planningStart, planningEnd, dynamicMaterialFloor, stageOverlap, batchDraftKey, occupancyPristine, occupancyInsertLog);
            }
            else
            {
                tasks = ScheduleBackward(demand, operations, routingGraph, constraints, resourceOccupancy, planningStart, planningEnd, dynamicMaterialFloor, stageOverlap, batchDraftKey, occupancyPristine, occupancyInsertLog);
            }
            SolverDiagnostics.HotspotEnd(swDir, SolverDiagnostics.Hotspot.ScheduleBackward);
        }
        else if (direction == "FORWARD")
        {
            swDir = SolverDiagnostics.HotspotStart();
            tasks = ScheduleForward(demand, operations, routingGraph, constraints, resourceOccupancy, planningStart, planningEnd, dynamicMaterialFloor, stageOverlap, batchDraftKey, occupancyPristine, occupancyInsertLog);
            SolverDiagnostics.HotspotEnd(swDir, SolverDiagnostics.Hotspot.ScheduleForward);
        }
        else if (direction == "MIXED")
        {
            // MIXED：先尝试倒排，失败则转正排（§八 8.3 Mixed模式）。
            //   本分支**只**服务显式 MIXED；`AUTO` 已在上方按 B-005 自决为具体方向或（信号冲突时）MIXED。
            //   V1_4 NEW-05：倒排失败转正排**必须先撤销倒排残留**（见 `RunBackwardThenForwardOnIsolation`）。
            tasks = RunBackwardThenForwardOnIsolation(
                demand, operations, routingGraph, constraints, resourceOccupancy,
                planningStart, planningEnd, dynamicMaterialFloor, stageOverlap,
                batchDraftKey, occupancyPristine, occupancyInsertLog);
        }
        else
        {
            // 未知 Direction：2号位 投影侧 `SolverStrategyModeMap.ToDirection` 已对未知枚举防御为 "BACKWARD"，
            // 故此处理论不可达；万一到达，保持历史行为（等效 MIXED），**不改变结果**。
            //   V1_4 NEW-05：同一条「倒排部分成功后失败」缺陷在本分支**同样存在**（同一段旧代码形状），
            //   故一并走隔离/回滚路径 —— 仅在**确有残留**时才与整改前不同（残留本就是缺陷）。
            tasks = RunBackwardThenForwardOnIsolation(
                demand, operations, routingGraph, constraints, resourceOccupancy,
                planningStart, planningEnd, dynamicMaterialFloor, stageOverlap,
                batchDraftKey, occupancyPristine, occupancyInsertLog);
        }

        return tasks;
    }

    /// <summary>
    /// V1_4 NEW-05：MIXED（及等效 MIXED 的未知 Direction）「先倒排、失败转正排」的**隔离 + 回滚**执行。
    ///
    /// 【缺陷（本号位核对：**成立**，且为**历史遗留**，非本 Commit 新引入）】
    ///   旧实现在**同一份** `resourceOccupancy` / `ProductTimeline` / `occupancyInsertLog` 上跑倒排，
    ///   返回空即**原样复用**同一状态再跑正排。而倒排是**逐工序**写状态的
    ///   （`ScheduleBackward` 每成功安排一道即 `AddOccupancyWindow` + `ProductTimeline.Place`），
    ///   中途某道失败只 `return new List<FinalTaskDraft>()` ⇒ **已成功工序的占用残留**（幽灵占用，
    ///   INV-CAL-001）并污染正排找槽 ⇒ 「倒排最后一道成功、上一道失败、正排成功」时
    ///   **最终占用 ≠ FinalTask**。
    ///
    /// 【整改】倒排尝试运行在**独立的插入日志 + 时间线快照 + 追踪水位**上；失败转正排**之前**按身份
    ///   **彻底撤销**倒排写入（占用走 `RollbackInsertedOccupancyWindows` 身份回滚、时间线还原、
    ///   `TraceNotes` 按水位截除）⇒ 正排从**与倒排前一致**的初始状态开始。
    ///   复用 F-01 的**有序回滚原语**（不新增机制），并覆盖**普通非合批主路径**（本方法即该主路径）。
    /// </summary>
    private List<FinalTaskDraft> RunBackwardThenForwardOnIsolation(
        LogicalProductionDemand demand,
        List<OperationNode> operations,
        RoutingGraph routingGraph,
        ConstraintContext constraints,
        Dictionary<int, List<TimeWindow>> resourceOccupancy,
        DateTime planningStart,
        DateTime planningEnd,
        DateTime dynamicMaterialFloor,
        StageOverlapParams stageOverlap,
        string? batchDraftKey,
        Dictionary<int, List<TimeWindow>>? occupancyPristine,
        List<(int ResourceId, TimeWindow Window)>? occupancyInsertLog)
    {
        // 倒排尝试：独立插入日志 —— 失败即整体撤销，**成功才并入**调用方日志（调用方回滚契约不变）。
        // 键集基线取入口拍的那一份（见 `_occupancyBaselineResourceIds`）；未走入口时回落现算。
        var backwardBaselineResourceIds = _occupancyBaselineResourceIds ?? CaptureOccupancyResourceIds(resourceOccupancy);
        var backwardInsertLog = new List<(int ResourceId, TimeWindow Window)>();
        var timelineBeforeBackward = constraints.ProductTimeline.Clone();
        var traceWatermark = constraints.TraceNotes.Count;

        var tasks = ScheduleBackward(
            demand, operations, routingGraph, constraints, resourceOccupancy,
            planningStart, planningEnd, dynamicMaterialFloor, stageOverlap,
            batchDraftKey, occupancyPristine, backwardInsertLog);

        if (tasks.Count > 0)
        {
            occupancyInsertLog?.AddRange(backwardInsertLog);
            return tasks;
        }

        // ── 倒排失败（可能**部分成功**）⇒ 转正排前彻底撤销倒排残留（占用 / 时间线 / 追踪）──
        var unmatched = RollbackInsertedOccupancyWindows(
            resourceOccupancy, backwardBaselineResourceIds, backwardInsertLog);
        SolverDiagnostics.CountOccupancyRollbackUnmatched(unmatched);
        SolverDiagnostics.CountMixedBackwardRollbackWindows(backwardInsertLog.Count - unmatched);
        constraints.ProductTimeline = timelineBeforeBackward;
        if (constraints.TraceNotes.Count > traceWatermark)
        {
            constraints.TraceNotes.RemoveRange(
                traceWatermark, constraints.TraceNotes.Count - traceWatermark);
        }

        return ScheduleForward(
            demand, operations, routingGraph, constraints, resourceOccupancy,
            planningStart, planningEnd, dynamicMaterialFloor, stageOverlap,
            batchDraftKey, occupancyPristine, occupancyInsertLog);
    }

    /// <summary>
    /// 倒排：从 RequiredAvailableTime 往前推
    /// P0-05修复：倒排也必须服从物料时间约束，Task不能早于Material AvailableTime
    /// </summary>
    private List<FinalTaskDraft> ScheduleBackward(
        LogicalProductionDemand demand,
        List<OperationNode> operations,
        RoutingGraph routingGraph,
        ConstraintContext constraints,
        Dictionary<int, List<TimeWindow>> resourceOccupancy,
        DateTime planningStart,
        DateTime planningEnd,
        DateTime dynamicMaterialFloor,
        StageOverlapParams stageOverlap,
        string? batchDraftKey = null,
        Dictionary<int, List<TimeWindow>>? occupancyPristine = null,   // 2026-10-08 COW：透传
        List<(int ResourceId, TimeWindow Window)>? occupancyInsertLog = null)   // 2026-10-10 V1_3 F-01：插入身份日志（透传）
    {
        var tasks = new List<FinalTaskDraft>();
        // M5 第一批：倒排锚用覆盖交期。
        // ⚠ 这里**刻意**不用 `EffectiveDueJudgementBound`：锚点是「往前推的起点」，不是「是否延期的判定」。
        //   锚在客户 DATE 当天 00:00 是保守的（排完必然早于交期日整天），不会产出假延期；
        //   改成次日 00:00 会把整份倒排计划整体后移一天，属输出口径变更，不在 0号位 2026-10-31 v3.0:18 的裁决范围内。
        var currentEndTime = constraints.EffectiveDue(demand);

        // P0-05修复：获取物料最早可用时间，作为倒排的硬约束下界
        // 块4（任务喂任务）：合并子件完成时间，父件不能早于子件完成
        var materialEarliestTime = GetMaterialEarliestTime(
            demand.AllocationSequence,
            demand.NetOutputQty,
            constraints,
            planningStart,
            dynamicMaterialFloor,
            out bool isMaterialSufficient);

        // P0-05修复：物料总量不足时，标记为业务Unscheduled（不是技术失败）
        if (!isMaterialSufficient)
        {
            // 2026-10-25 未排原因自报（2号位 §7.1）：与「无合格资源」「无可用时间槽」分开登记 ——
            //   三者指向完全相反的方向（采购/工艺主数据/产能日历），混成一个泛化出口就无法定位。
            RecordPhase2Block(constraints, demand.LogicalDemandKey,
                Phase2BlockCodes.NoMaterial,
                Phase2BlockCodes.NoMaterial,
                Phase2BlockEvidence.FactInput,
                $"P2_NO_MATERIAL(倒排)：需求 {demand.NetOutputQty} × 物料 {demand.MaterialId} "
                + "总量不足（`GetMaterialEarliestTime` 判 `isMaterialSufficient=false`）"
                + "⇒ 工序循环一次没进，槽位检索 0 次。");
            return new List<FinalTaskDraft>(); // 物料总量不足
        }

        // 2026-10-25 未排原因自报：物料够但**工序列表为空** —— 旧实现会静默返回空列表（无一字留痕）。
        if (operations.Count == 0)
        {
            RecordPhase2Block(constraints, demand.LogicalDemandKey,
                Phase2BlockCodes.NoOperations,
                Phase2BlockCodes.NoOperations,
                Phase2BlockEvidence.FactInput,
                "P2_NO_OPERATIONS(倒排)：物料足够，但裁出的工序列表为空 ⇒ 循环一次没进，槽位检索 0 次"
                + "（Routing 拓扑裁剪结果为空：检查 StartStageCode/StartOperationCode 与 Routing 是否对得上）。");
            return new List<FinalTaskDraft>();
        }

        // 从最后一道工序往前倒推
        for (int i = operations.Count - 1; i >= 0; i--)
        {
            var operation = operations[i];

            // OperationPlanningMode 分型（0号位 20260922）：非资源工序（UNCONSTRAINED/WAIT_ONLY）
            // 不占资源、保留工艺时间走链 —— 以 currentEndTime 为锚倒推产 ResourceId=NULL 的 Task，不判失败。
            if (IsNonResourceMode(operation.OperationPlanningMode))
            {
                // ── 2026-12-16 D1-a 第二步：非资源工序倒排**同样服从物料/前置硬下界** ──
                //   【实测缺口】本分支此前**完全不读** `materialEarliestTime`：锚点直接取 `currentEndTime`
                //   （交期派生）⇒ 交期紧时 Task 开工可早于物料可用/前置工艺完成时刻。
                //   有限产能资源分支有这道闸（`candidateStart < materialEarliestTime ⇒ 放弃该资源`），
                //   非资源分支没有 ⇒ 同一份下界两类工序**口径不一致**。
                //   本次把链首无 OP 段的 LT 推成硬下界后，该缺口会让 A1 修复退化成**半修**
                //   （反例 `A1第二步_倒排交期早于前置完成_仍不得早于链首LT下界` 实测开工 00:50 < 下界 07:00）。
                //   【口径】与资源分支同向：**宁可延到交期之后（如实产延期），也不得早于硬下界**。
                //   资源分支是「放弃 ⇒ 未排」，非资源工序不占资源、没有「找不到槽」这回事，
                //   故取**下界夹取**（把锚点抬到刚好让开工落在下界上），不新造未排。
                var nonResourceFloor = materialEarliestTime > planningStart ? materialEarliestTime : planningStart;
                var nonResourceAnchor = currentEndTime;
                if (nonResourceFloor > DateTime.MinValue)
                {
                    var probe = CreateNonResourceTask(demand, operation, nonResourceAnchor, backward: true, batchDraftKey);
                    if (probe.PlannedStartTime < nonResourceFloor)
                    {
                        nonResourceAnchor += nonResourceFloor - probe.PlannedStartTime;
                    }
                }

                var nonResourceTask = CreateNonResourceTask(demand, operation, nonResourceAnchor, backward: true, batchDraftKey);
                tasks.Insert(0, nonResourceTask);   // 倒序插入
                // 更新倒排锚：本工序开始时间（含 LagTime）
                currentEndTime = nonResourceTask.PlannedStartTime;
                if (i > 0)
                {
                    var prevOperation = operations[i - 1];
                    var lagTime = GetLagTime(
                        OperationNodeKey.Of(prevOperation.StageCode, prevOperation.OperationCode),
                        OperationNodeKey.Of(operation.StageCode, operation.OperationCode),
                        routingGraph);
                    currentEndTime = currentEndTime.AddMinutes(-(double)lagTime);

                    // R09-③（2026-10-29）：倒排时「中间无 Routing Stage」的提前期要让前序**更早**结束。
                    currentEndTime = RoutelessLeadTimePolicy.Retreat(
                        constraints.Request, constraints, demand,
                        prevOperation.StageCode, operation.StageCode, currentEndTime);
                }
                continue;
            }

            // 查找合格资源（P1-11：软偏好资源优先，Preferred 最前、Fallback 次之）
            // 2026-12-09（G5）：把「资格解析 + 排序」单独计时（纯观测，未开作用域零开销）。
            long swEligible = SolverDiagnostics.HotspotStart();
            var eligibleResources = OrderResourcesByPreference(
                demand,
                GetEligibleResources(demand.MaterialId, operation, constraints),
                constraints,
                operation.OperationCode,
                operation.StageCode);   // P1-02：软偏好仅作用于当前承接工序（身份 = StageCode + OperationCode）
            SolverDiagnostics.HotspotEnd(swEligible, SolverDiagnostics.Hotspot.EligibleResolve);
            if (eligibleResources.Count == 0)
            {
                RecordPhase2Block(constraints, demand.LogicalDemandKey,
                    Phase2BlockCodes.NoEligibleResource,
                    Phase2BlockCodes.NoEligibleResource,
                    Phase2BlockEvidence.FactInput,
                    "P2_NO_ELIGIBLE_RESOURCE(倒排)："
                    + $"Stage='{operation.StageCode}' Op='{operation.OperationCode}' "
                    + $"Dept={operation.ProductionDepartmentId} Route='{operation.RouteCode}' PathId={operation.PathId} "
                    + "⇒ `OperationResourceEligibility` 未命中**任何**设备"
                    + "（合格资源判定键无 StageCode，同码跨 Stage 会互相顶替）"
                    + "⇒ 资源循环一次没进，槽位检索 0 次。");
                return new List<FinalTaskDraft>(); // 无合格资源（FINITE_RESOURCE fail-closed）
            }

            // 2026-10-25（2号位《PV195 零任务定位》§4.3）：槽位出口三分成因的读数基线。纯观测。
            var opAttemptBase = SolverDiagnostics.LiveCounters?.SlotSearchAttempts ?? 0;
            var opSearchBase = SolverDiagnostics.LiveCounters?.SlotSearches ?? 0;
            var capacityFactorMissingResources = 0;

            // 尝试在合格资源上找时间槽
            FinalTaskDraft? scheduledTask = null;
            foreach (var resourceId in eligibleResources)
            {
                // P0-04修复：Duration = StandardDuration × PlannedProcessQty ÷ CapacityFactor
                // 第4轮Setup修复：加上SetupTime占用资源时间轴
                // 第5轮修复：CapacityFactor缺失或非法时不能继续
                var capacityFactor = GetCapacityFactor(demand.MaterialId, operation, resourceId, constraints);
                if (capacityFactor == null || capacityFactor <= 0)
                {
                    // ── R2-F2（0号位 2026-10-14 第六轮 §四 逐字：「**不得因为一个非法替代资源就把其它合法资源
                    //    一起封杀**」）── 某资源缺系数 / 系数 ≤ 0 只说明**这一个资源**算不出时长 ⇒ 跳过它、
                    //    继续试下一个合格资源；**不得**因此放弃整条需求。
                    //   ⚠ 原实现是 `return new List<FinalTaskDraft>()`：在**资源循环内**直接返回空 ⇒ 一个非法
                    //     替代资源会把该工序**其余全部合法资源**一起弃掉。Phase4 同判据用的却是 `continue`
                    //     （`PhaseFourLocalRepair.cs:1154` / `:1670`，行号 2026-10-25 复核）⇒ 该缺陷被「Phase4 局部修复把这笔账补排回来」
                    //     遮住，**最终结果看起来一致**（「结果一致性」护栏 ≠ 鉴别性反证）。
                    //   ⚠ 行为边界：若**全部**合格资源都不合法，循环自然走空 ⇒ 下方 `scheduledTask == null`
                    //     仍返回空列表，与旧行为**完全一致**；仅当存在**合法替代资源**时才改变结果 —— 正是本条要求。
                    //   回归锁：`OperationPlanningModeContractTests.R2F_09d`（整改前实测红）。
                    capacityFactorMissingResources++;   // §4.3-1 成因③：本资源缺系数/系数非法（只跳过它，不封杀其余）
                    continue; // CapacityFactor缺失/非法 ⇒ 跳过该资源（与 Phase4 同语义）
                }
                var adjustedDuration = operation.StandardDuration * demand.PlannedProcessQty / capacityFactor.Value;
                var processDuration = TimeSpan.FromMinutes((double)adjustedDuration);

                // P1-02 item1 接线（阶段二）：倒排 Setup 同样走规则查找（v1.2 §2/§5），不再读 RoutingOperation.SetupTime。
                // Setup 影响 candidateStart 反推，有界迭代至解析收敛（≤4轮：以当前 Setup 搜槽 → 槽起点前产品重解析 → 变化则重搜）；
                // 未收敛/无槽 → 该资源不可行（与旧「找不到槽→下一资源」语义一致）。
                // P1-02（StageOverlap）：上游完成转运批量后下游可提前开工，倒排把上游结束时间后延 overlapExtension。
                var overlapExtension = GetOverlapExtension(operation, demand.PlannedProcessQty, processDuration, stageOverlap);

                decimal setupMinutes = 0m;
                TimeWindow? foundSlot = null;
                SetupOptimizer.SetupResolution? convergedResolution = null;   // SetupSource 填充：记录收敛解析结果
                for (int iter = 0; iter < 4; iter++)
                {
                    var totalDuration = processDuration + TimeSpan.FromMinutes((double)setupMinutes);

                    // 计算候选时间窗（包含Setup占用）
                    var candidateEnd = currentEndTime + overlapExtension;
                    var candidateStart = candidateEnd - totalDuration;

                    // P0-05修复：倒排Task不能早于物料可用时间；也不能早于计划期起点
                    if (candidateStart < materialEarliestTime || candidateStart < planningStart)
                    {
                        foundSlot = null;
                        break;
                    }

                    var slot = FindBackwardSlot(
                        candidateStart,
                        candidateEnd,
                        resourceId,
                        constraints,
                        resourceOccupancy,
                        planningStart,
                        earliestAllowed: materialEarliestTime > planningStart ? materialEarliestTime : planningStart);

                    if (!slot.HasValue)
                    {
                        foundSlot = null;
                        break;
                    }

                    var resolved = SetupOptimizer.ResolveSetupCore(
                        operation.OperationCode, operation.ProductionDepartmentId, operation.StageCode, resourceId,
                        constraints.ProductTimeline.GetPrevMaterial(resourceId, slot.Value.Start),
                        demand.MaterialId, constraints.SetupExactRules, constraints.SetupDefaultRules);

                    if (resolved.SetupMinutes == setupMinutes)
                    {
                        foundSlot = slot;   // 收敛：占用窗与规则解析值一致
                        convergedResolution = resolved;   // SetupSource 填充：收敛值即实际命中类型
                        break;
                    }
                    setupMinutes = resolved.SetupMinutes;   // 未收敛：以新 Setup 重搜
                }

                if (foundSlot.HasValue)
                {
                    // 找到可用槽 → 生成任务
                    // Task的PlannedStartTime是加工开始时间（不含Setup）
                    var setupDuration = TimeSpan.FromMinutes((double)setupMinutes);
                    var taskStart = foundSlot.Value.Start + setupDuration;
                    var taskSetupSource = convergedResolution.HasValue
                        ? SetupOptimizer.SetupOutcomeToSource(convergedResolution.Value.Outcome)
                        : null;
                    scheduledTask = CreateTask(demand, operation, resourceId, taskStart, foundSlot.Value.End, adjustedDuration, setupMinutes, constraints, taskSetupSource, batchDraftKey);

                    // 更新资源占用：从Setup开始到End结束
                    // 2026-10-08 COW + 有序插入：先脱钩，再按 Start 二分定位插入（维持读端可二分的不变式）
                    AddOccupancyWindow(resourceOccupancy, occupancyPristine, resourceId,
                        new TimeWindow(foundSlot.Value.Start, foundSlot.Value.End), occupancyInsertLog);
                    constraints.ProductTimeline.Place(resourceId, foundSlot.Value.End, demand.MaterialId, TimelinePlaceSource.Phase2ScheduleA);

                    // P0-17修复：应用Routing LagTime到前序工序的结束时间约束
                    // currentEndTime应该是加工开始时间（Setup之前）
                    currentEndTime = foundSlot.Value.Start;
                    if (i > 0)
                    {
                        var prevOperation = operations[i - 1];
                        var lagTime = GetLagTime(
                            OperationNodeKey.Of(prevOperation.StageCode, prevOperation.OperationCode),
                            OperationNodeKey.Of(operation.StageCode, operation.OperationCode),
                            routingGraph);
                        currentEndTime = currentEndTime.AddMinutes(-(double)lagTime);

                        // R09-③（2026-10-29）：倒排时「中间无 Routing Stage」的提前期要让前序**更早**结束。
                        currentEndTime = RoutelessLeadTimePolicy.Retreat(
                            constraints.Request, constraints, demand,
                            prevOperation.StageCode, operation.StageCode, currentEndTime);
                    }
                    break;
                }
            }

            if (scheduledTask == null)
            {
                RecordPhase2Block(constraints, demand.LogicalDemandKey,
                    Phase2BlockCodes.NoSlot,
                    Phase2BlockCodes.NoSlot,
                    // ★ 找槽全失败 = 技术未求解，**不是**产能不足/业务无解的证明（0号位 v2.6 I-07 明文）
                    Phase2BlockEvidence.Technique,
                    "Phase2 出口=P2_NO_SLOT(倒排)："
                    + $"Stage='{operation.StageCode}' Op='{operation.OperationCode}' "
                    + $"合格资源 {eligibleResources.Count} 个**全部**排不进"
                    + $"；成因={DescribeNoSlotCause(eligibleResources, demand, operation, constraints, capacityFactorMissingResources)}"
                    + $"；本工序找槽尝试={Math.Max(0, (SolverDiagnostics.LiveCounters?.SlotSearchAttempts ?? 0) - opAttemptBase)} 次"
                    + $"、槽位检索={Math.Max(0, (SolverDiagnostics.LiveCounters?.SlotSearches ?? 0) - opSearchBase)} 次"
                    + $"（Run 累计尝试={SolverDiagnostics.LiveCounters?.SlotSearchAttempts ?? 0}）。");
                return new List<FinalTaskDraft>(); // 排程失败
            }

            tasks.Insert(0, scheduledTask); // 倒序插入
        }

        return tasks;
    }

    /// <summary>
    /// 正排：从物料可用时间往后推
    /// P0-17修复：应用Routing LagTime到工序间时间依赖
    /// 第4轮C2修复：按真实DAG依赖执行，不串行化并行分支
    /// </summary>
    private List<FinalTaskDraft> ScheduleForward(
        LogicalProductionDemand demand,
        List<OperationNode> operations,
        RoutingGraph routingGraph,
        ConstraintContext constraints,
        Dictionary<int, List<TimeWindow>> resourceOccupancy,
        DateTime planningStart,
        DateTime planningEnd,
        DateTime dynamicMaterialFloor,
        StageOverlapParams stageOverlap,
        string? batchDraftKey = null,
        Dictionary<int, List<TimeWindow>>? occupancyPristine = null,   // 2026-10-08 COW：透传
        List<(int ResourceId, TimeWindow Window)>? occupancyInsertLog = null)   // 2026-10-10 V1_3 F-01：插入身份日志（透传）
    {
        var tasks = new List<FinalTaskDraft>();

        // 获取物料最早可用时间
        // P0-05修复：传入所需数量，根据累计可用量确定启动时间，并验证总量是否足够
        // 块4（任务喂任务）：合并子件完成时间，父件不能早于子件完成
        long swFwdPre = SolverDiagnostics.HotspotStart();
        var materialEarliestStart = GetMaterialEarliestTime(
            demand.AllocationSequence,
            demand.NetOutputQty,
            constraints,
            planningStart,
            dynamicMaterialFloor,
            out bool isMaterialSufficient);
        SolverDiagnostics.HotspotEnd(swFwdPre, SolverDiagnostics.Hotspot.ScheduleFwdPreamble);

        // P0-05修复：物料总量不足时，标记为业务Unscheduled（不是技术失败）
        if (!isMaterialSufficient)
        {
            // 2026-10-25 未排原因自报（2号位 §7.1）：与「无合格资源」「无可用时间槽」分开登记。
            RecordPhase2Block(constraints, demand.LogicalDemandKey,
                Phase2BlockCodes.NoMaterial,
                Phase2BlockCodes.NoMaterial,
                Phase2BlockEvidence.FactInput,
                $"P2_NO_MATERIAL(正排)：需求 {demand.NetOutputQty} × 物料 {demand.MaterialId} "
                + "总量不足（`GetMaterialEarliestTime` 判 `isMaterialSufficient=false`）"
                + "⇒ 工序循环一次没进，槽位检索 0 次。");
            return new List<FinalTaskDraft>(); // 物料总量不足
        }

        // 2026-10-25 未排原因自报：物料够但**工序列表为空** —— 旧实现会静默返回空列表（无一字留痕）。
        if (operations.Count == 0)
        {
            RecordPhase2Block(constraints, demand.LogicalDemandKey,
                Phase2BlockCodes.NoOperations,
                Phase2BlockCodes.NoOperations,
                Phase2BlockEvidence.FactInput,
                "P2_NO_OPERATIONS(正排)：物料足够，但裁出的工序列表为空 ⇒ 循环一次没进，槽位检索 0 次"
                + "（Routing 拓扑裁剪结果为空：检查 StartStageCode/StartOperationCode 与 Routing 是否对得上）。");
            return new List<FinalTaskDraft>();
        }

        // 第4轮C2修复：记录每个Operation的实际完成时间，用于DAG依赖计算。
        // 0号位 2026-09-29 裁决 §5.3：键升维为 (StageCode, OperationCode) —— 同码跨 Stage 时
        // 旧单键会让两个 Stage 的同名工序**互相覆盖**（完成时间串台）。
        var operationEndTimes = new Dictionary<OperationNodeKey, DateTime>();

        // 第4轮P7修复：记录每个Operation的阈值启动时间（完成TransferBatchSize数量的时间）
        // 用于Stage overlap：下游工序可在上游达到TransferBatchSize后启动，无需等待全部完成
        var operationThresholdTimes = new Dictionary<OperationNodeKey, DateTime>();

        // 从第一道工序往后推
        for (int i = 0; i < operations.Count; i++)
        {
            var operation = operations[i];
            var operationKey = OperationNodeKey.Of(operation.StageCode, operation.OperationCode);

            // 第4轮C2修复：计算当前Operation的真实最早开始时间
            // 1. 如果是根工序（无前驱），从物料可用时间开始
            // 2. 如果有前驱，从所有前驱的（结束时间+Lag）中取最大值
            DateTime earliestStart = materialEarliestStart;

            if (routingGraph.Dependencies.TryGetValue(operationKey, out var predecessorEdges))
            {
                // 有前驱：遍历所有前驱边，计算最晚的（前驱结束时间+Lag）
                // 第4轮P7修复：如果前驱配置了TransferBatchSize，使用阈值时间而非完成时间
                foreach (var edge in predecessorEdges)
                {
                    if (operationEndTimes.TryGetValue(edge.From, out var predecessorEnd))
                    {
                        // 检查前驱工序是否配置了TransferBatchSize（P1-02：受 AllowOverlap 门控 + 冻结 TransferBatchQty 回落）
                        DateTime effectiveTime = predecessorEnd;
                        if (stageOverlap.AllowOverlap
                            && routingGraph.Operations.TryGetValue(edge.From, out var predecessorOp)
                            && GetEffectiveTransferBatch(predecessorOp, stageOverlap).HasValue
                            && operationThresholdTimes.TryGetValue(edge.From, out var thresholdTime))
                        {
                            // 有阈值配置且已计算阈值时间，使用阈值时间
                            effectiveTime = thresholdTime;
                        }

                        var candidateStart = effectiveTime.AddMinutes((double)edge.LagTime);

                        // ── R09-③（2026-10-29 落码）跨 Stage 边：补上「**中间**无 Routing Stage」的提前期 ──
                        //   改造前这里只看 Routing 边的 `LagTime`，链上「有 Routing → 无 Routing → 有 Routing」
                        //   中间那个 Stage **不占任何时间** ⇒ 下游工序被排得比工艺允许的更早。
                        //   ⚠ 只在**换了 Stage** 时生效（同 Stage 内换工序不存在「中间 Stage」）；
                        //     无登记的段原值返回 ⇒ 与改造前**逐字一致**（V1 单路径归一化下亦是空表）。
                        candidateStart = RoutelessLeadTimePolicy.Advance(
                            constraints.Request, constraints, demand,
                            edge.From.StageCode, operation.StageCode, candidateStart);
                        if (candidateStart > earliestStart)
                        {
                            earliestStart = candidateStart;
                        }
                    }
                }
            }

            // ── 2026-11-03｜**Stage 固定交接等待**（冻结 v2.0 `:17` / 合同 v1.1 §五；此前本仓零读取）──
            //   逐字口径（`DomainSolveRequest.StageHandoffWaitRules` 载体注释）：
            //     `IsActive==true` 且 `(FactoryCode, FromStageCode, ToStageCode)` 全等命中；A→B 与 B→A 独立；
            //     取**本批内 `FromStage` 全部 Task 的最晚 `PlannedEndTime`** 之后**加一次** `WaitMinutes`
            //     （**不按数量乘**）；不建物流 Task、不借 `StageLeadTimeParam`。
            //   ⚠ 与上方 `LagTime` / `RoutelessLeadTimePolicy` **并列叠加**：三者都是「只抬不降」，取 max。
            earliestStart = ApplyStageHandoffWait(earliestStart, demand, operation.StageCode, tasks, constraints);

            // OperationPlanningMode 分型（0号位 20260922）：非资源工序（UNCONSTRAINED/WAIT_ONLY）
            // 不占资源、保留工艺时间走链 —— 产 ResourceId=NULL 的 Task，不判失败（FINITE_RESOURCE 才 fail-closed）。
            if (IsNonResourceMode(operation.OperationPlanningMode))
            {
                var nonResourceTask = CreateNonResourceTask(demand, operation, earliestStart, backward: false, batchDraftKey);
                tasks.Add(nonResourceTask);
                operationEndTimes[operationKey] = nonResourceTask.PlannedEndTime;
                continue;
            }

            // 查找合格资源（P1-11：软偏好资源优先，Preferred 最前、Fallback 次之）
            // 2026-12-09（G5）：把「资格解析 + 排序」单独计时（纯观测，未开作用域零开销）。
            long swEligible = SolverDiagnostics.HotspotStart();
            var eligibleResources = OrderResourcesByPreference(
                demand,
                GetEligibleResources(demand.MaterialId, operation, constraints),
                constraints,
                operation.OperationCode,
                operation.StageCode);   // P1-02：软偏好仅作用于当前承接工序（身份 = StageCode + OperationCode）
            SolverDiagnostics.HotspotEnd(swEligible, SolverDiagnostics.Hotspot.EligibleResolve);
            if (eligibleResources.Count == 0)
            {
                // 2026-11-02（纯观测）：五元组未命中时，把该物料**实际有哪些**资格键打出来 ——
                //   分清「该物料一条资格行都没有」（上游/源数据）与「有行、但部门/Route/Path/工序对不上」
                //   （可能是需求侧部门写错，也可能是判定键口径问题）。此前这两种报文一模一样。
                var existedKeys = constraints.GetEligibilityKeysForMaterial(demand.MaterialId);
                var existedDesc = existedKeys.Count == 0
                    ? "该物料在本次输入里**没有任何**资格行"
                    : $"该物料有 {existedKeys.Count} 条资格行，"
                      + $"部门={string.Join("/", existedKeys.Select(k => k.ProductionDepartmentId).Distinct().Take(6))} "
                      + $"Route={string.Join("/", existedKeys.Select(k => k.RouteCode).Distinct().Take(4))} "
                      + $"Path={string.Join("/", existedKeys.Select(k => k.PathId).Distinct().Take(4))} "
                      + $"工序={string.Join("/", existedKeys.Select(k => k.OperationCode).Distinct().Take(6))}";

                RecordPhase2Block(constraints, demand.LogicalDemandKey,
                    Phase2BlockCodes.NoEligibleResource,
                    Phase2BlockCodes.NoEligibleResource,
                    Phase2BlockEvidence.FactInput,
                    "P2_NO_ELIGIBLE_RESOURCE(正排)："
                    + $"Stage='{operation.StageCode}' Op='{operation.OperationCode}' "
                    + $"Dept={operation.ProductionDepartmentId} Route='{operation.RouteCode}' PathId={operation.PathId} "
                    + "⇒ `OperationResourceEligibility` 未命中**任何**设备"
                    + "（合格资源判定键无 StageCode，同码跨 Stage 会互相顶替）"
                    + $"⇒ 资源循环一次没进，槽位检索 0 次。［归因：{existedDesc}］");
                return new List<FinalTaskDraft>(); // 无合格资源（FINITE_RESOURCE fail-closed）
            }

            // 2026-10-25（2号位《PV195 零任务定位》§4.3）：槽位出口三分成因的读数基线。纯观测。
            var opAttemptBase = SolverDiagnostics.LiveCounters?.SlotSearchAttempts ?? 0;
            var opSearchBase = SolverDiagnostics.LiveCounters?.SlotSearches ?? 0;
            var capacityFactorMissingResources = 0;

            // 尝试在合格资源上找时间槽
            FinalTaskDraft? scheduledTask = null;

            // ── 2026-11-27（0号位 执行函 v1.7 §B-2「1有责任修正不合理 first-fit」）──
            //   **缺陷**：旧实现按候选顺序 first-fit —— **一找到可容纳的资源就 break**。于是「同优先、同资格、
            //   同硬约束」的等价资源里，谁先出现在资格表行序里谁就把活全吃掉；后面的同层资源即使同样可用、
            //   甚至更早完成，也永远轮不到。实测：物料 62137 的 `TJ_ASSY/M101` 有 15 台等价设备
            //   （Priority 全 100、CapacityFactor 全 1.0、日历全 267 窗），其中 **8 台全年零 Task**，
            //   `ASSY_SLOT_01` 一台吃 1,741 个 Task。
            //   **修法（只改选择口径，不增删候选、不碰任何硬约束）**：
            //     · 同 Priority 层内 —— 取 `occSlot.End` **最早**的候选（同刻取原顺序靠前者）；
            //     · 跨层 —— **严格尊重层序**：比已选中层更差的层直接跳过（连槽都不找，保持原早退成本）；
            //       更好层若因瓶颈/偏好重排而出现在后面，仍会被搜到并替换掉较差的已选层；
            //     · **显式排序的资源不参与时点比较**（需求级 Preferred/Fallback、ForceAnchor 锚点、
            //       有静态负荷的 PreferAnchor 锚点）—— 它们是业务指定的首选，保持「首个可容纳即胜出」，
            //       与改造前**逐字一致**；
            //     · 比较**无副作用**：`FindSlotWithDynamicSetup` / `FindForwardSlot` 只读日历与占用，
            //       此处**不**调 `CreateTask`、不写占用、不写时间线；**只对胜出方案**提交一次。
            var eligibilityKey = new EligibilityLookupKey(
                demand.MaterialId, operation.ProductionDepartmentId, operation.RouteCode,
                operation.PathId, operation.OperationCode);
            constraints.OperationResourcePriorities.TryGetValue(eligibilityKey, out var resourcePriorities);
            // ⚠ 没有 Priority 事实（上下文不是 Phase1 建的 / 键对不上）时**不得**退化成
            //   "全局最早完成"——0号位 v1.7 §B-2 明文禁止该口径。此时回落到改造前的 first-fit（见 takeImmediately）。
            var tieringAvailable = resourcePriorities is { Count: > 0 };
            int TierOf(int id)
                => resourcePriorities is not null && resourcePriorities.TryGetValue(id, out var p)
                    ? p
                    : int.MaxValue;   // 无 Priority 事实 ⇒ 全部并列成同一层（不与有值的层抢优先）

            // 理论下界（用于早退）：任何方案的完成时刻都不可能早于 `最早开始 + 最短加工时长`（Setup ≥ 0）。
            //   达到该下界即可立即收束 —— 「同层比较」不必把 15 台等价设备全部找一遍。
            //   这是**合法性下界**，不是优化预算截断：没达到下界时仍然全层比较，不会丢更早方案。
            TimeSpan minProcessDuration = TimeSpan.MaxValue;
            foreach (var ridLb in eligibleResources)
            {
                var cfLb = GetCapacityFactor(demand.MaterialId, operation, ridLb, constraints);
                if (cfLb is not > 0) continue;
                var dLb = TimeSpan.FromMinutes((double)(operation.StandardDuration * demand.PlannedProcessQty / cfLb.Value));
                if (dLb < minProcessDuration) minProcessDuration = dLb;
            }

            HashSet<int>? explicitlyRanked = null;
            void MarkExplicit(int? id)
            {
                if (id is int v && eligibleResources.Contains(v))
                {
                    (explicitlyRanked ??= new HashSet<int>()).Add(v);
                }
            }
            // 需求级显式偏好：与 `OrderResourcesByPreference` 同口径（含 Continuation 的身份收窄）。
            var preferenceApplies = !demand.IsContinuation
                || (string.Equals(operation.OperationCode, demand.StartOperationCode, StringComparison.Ordinal)
                    && (string.IsNullOrEmpty(demand.StartStageCode)
                        || string.Equals(operation.StageCode, demand.StartStageCode, StringComparison.Ordinal)));
            if (preferenceApplies)
            {
                int? preferred = null;
                if (!string.IsNullOrEmpty(demand.PreferredResourceCode)
                    && constraints.ResourceIdsByCode.TryGetValue(demand.PreferredResourceCode!, out var byCode))
                {
                    preferred = byCode;
                }
                preferred ??= demand.PreferredResourceId;
                MarkExplicit(preferred);
                MarkExplicit(demand.FallbackResourceId);
            }
            // R06 锚点：仅 ForceAnchor / 有负荷的 PreferAnchor 是「无条件排最前」⇒ 不参与时点比较；
            //   NotAnchor（排最后 = 不主动挤占）与 Auto 不在此列，仍按同层最早完成竞争。
            if (constraints.BottleneckAnchorResourceId is int anchorId
                && (constraints.BottleneckMode == DynamicBottleneckMode.ForceAnchor
                    || (constraints.BottleneckMode == DynamicBottleneckMode.PreferAnchor
                        && constraints.ResourcesWithStaticLoad.Contains(anchorId))))
            {
                MarkExplicit(anchorId);
            }

            int? bestTier = null;
            int bestResourceId = 0;
            TimeWindow bestOccSlot = default;
            decimal bestSetupMinutes = 0;
            decimal bestAdjustedDuration = 0;
            TimeSpan bestProcessDuration = default;
            SetupOptimizer.SetupResolution bestSetupResolution = default;
            var hasBest = false;
            // 2026-11-29（0号位 r14511 审核 §六 / G3 裁决）：**按期最优先**。
            //   Eligibility.Priority / 显式偏好 / 锚点都是 L4 软偏好，**不是跨层硬墙**；
            //   若高偏好资源要很久才有空、低偏好资源今天能按期 ⇒ 必须选后者（模型 E1）。
            var dueBound = constraints.EffectiveDueJudgementBound(demand);
            var bestOnTime = false;      // 当前胜者是否按期
            var bestExplicit = false;    // 当前胜者是否显式偏好/锚点（仅用于同为按期时的次序）

            // NotAnchor 的锚点「排最后」= **不主动挤占** ⇒ 它连「同层最早完成」也不参与竞争，
            //   只在其它资源**全部**排不进时兜底（与 `ApplyBottleneckOrdering` 把锚点移到末位同向；
            //   回归锁：`R06BottleneckModeSelectionTests.夹具A_NotAnchor_锚点排最后_改选R2`）。
            var deferredFound = false;
            int deferredResourceId = 0;
            TimeWindow deferredOccSlot = default;
            decimal deferredSetupMinutes = 0;
            decimal deferredAdjustedDuration = 0;
            TimeSpan deferredProcessDuration = default;
            SetupOptimizer.SetupResolution deferredSetupResolution = default;

            foreach (var resourceId in eligibleResources)
            {
                var tier = TierOf(resourceId);

                // P0-04修复：Duration = StandardDuration × PlannedProcessQty ÷ CapacityFactor
                // 第4轮Setup修复：加上SetupTime占用资源时间轴
                // 第5轮修复：CapacityFactor缺失或非法时不能继续
                var capacityFactor = GetCapacityFactor(demand.MaterialId, operation, resourceId, constraints);
                if (capacityFactor == null || capacityFactor <= 0)
                {
                    // ── R2-F2（0号位 2026-10-14 第六轮 §四 逐字：「**不得因为一个非法替代资源就把其它合法资源
                    //    一起封杀**」）── 某资源缺系数 / 系数 ≤ 0 只说明**这一个资源**算不出时长 ⇒ 跳过它、
                    //    继续试下一个合格资源；**不得**因此放弃整条需求。
                    //   ⚠ 原实现是 `return new List<FinalTaskDraft>()`：在**资源循环内**直接返回空 ⇒ 一个非法
                    //     替代资源会把该工序**其余全部合法资源**一起弃掉。Phase4 同判据用的却是 `continue`
                    //     （`PhaseFourLocalRepair.cs:1154` / `:1670`，行号 2026-10-25 复核）⇒ 该缺陷被「Phase4 局部修复把这笔账补排回来」
                    //     遮住，**最终结果看起来一致**（「结果一致性」护栏 ≠ 鉴别性反证）。
                    //   ⚠ 行为边界：若**全部**合格资源都不合法，循环自然走空 ⇒ 下方 `scheduledTask == null`
                    //     仍返回空列表，与旧行为**完全一致**；仅当存在**合法替代资源**时才改变结果 —— 正是本条要求。
                    //   回归锁：`OperationPlanningModeContractTests.R2F_09d`（整改前实测红）。
                    capacityFactorMissingResources++;   // §4.3-1 成因③：本资源缺系数/系数非法（只跳过它，不封杀其余）
                    continue; // CapacityFactor缺失/非法 ⇒ 跳过该资源（与 Phase4 同语义）
                }
                var adjustedDuration = operation.StandardDuration * demand.PlannedProcessQty / capacityFactor.Value;
                var processDuration = TimeSpan.FromMinutes((double)adjustedDuration);

                // P1-02 item1 接线（阶段二）：Setup = 规则查找「当前工序+当前设备+前产品→当前产品」（v1.2 §2/§5），
                // RoutingOperation.SetupTime 不再读取（§1.2/§20.3 废止运行真相）；§12：Setup 从候选槽评价阶段参与，
                // 动态 Setup 与槽位置的相互依赖由 FindSlotWithDynamicSetup 有界迭代解决。
                long swFwdSetup = SolverDiagnostics.HotspotStart();
                // ── 2026-12-04（K07 生产候选适配器，v2.16 §K07）：P2 生产调用点接产品身份 ──
                //   默认 Off ⇒ 仍走 `FindSlotWithDynamicSetup`，程序集行为逐字不变。
                //   受控启用 ⇒ 走 `FindSlotWithAdapter`：占用块带**产品身份**（来自 `ProductTimeline`），
                //   两侧 Setup 由统一原语**逐候选**评价；返回的 Slot.Start 与本处约定相同
                //   （= 空闲起点 / Setup 起点，加工起点另加 setupMinutes，见下方 `taskStart`）。
                //   ⚠ 与原语内部再找槽不重复：适配器直接调 `K07SlotAdapter.LocateForward`，
                //     不再经 `FindForwardSlot` 回调。
                (TimeWindow Slot, decimal SetupMinutes, SetupOptimizer.SetupResolution Resolution)? found;
                if (_k07AdapterMode != K07AdapterMode.Off)
                {
                    found = SetupOptimizer.FindSlotWithAdapter(
                        earliestStart, processDuration, resourceId,
                        operation.OperationCode, operation.ProductionDepartmentId, operation.StageCode,
                        demand.MaterialId, constraints,
                        BuildAdapterOccupancyEntries(resourceId, resourceOccupancy, constraints));
                    _k07Adapter?.RecordForwardSetupContext(found.HasValue);
                }
                else
                {
                    found = SetupOptimizer.FindSlotWithDynamicSetup(
                        earliestStart, processDuration, resourceId,
                        operation.OperationCode, operation.ProductionDepartmentId, operation.StageCode, demand.MaterialId,
                        constraints.ProductTimeline, constraints.SetupExactRules, constraints.SetupDefaultRules,
                        (f, total) => FindForwardSlot(f, total, resourceId, constraints, resourceOccupancy, planningEnd));
                }
                SolverDiagnostics.HotspotEnd(swFwdSetup, SolverDiagnostics.Hotspot.ScheduleFwdSetup);

                if (!found.HasValue)
                {
                    continue;
                }

                var (occSlotCandidate, setupMinutesCandidate, setupResolutionCandidate) = found.Value;

                // NotAnchor 的锚点：不参与同层时点竞争，只留作兜底（见上方 deferred 声明）。
                if (constraints.BottleneckMode == DynamicBottleneckMode.NotAnchor
                    && constraints.BottleneckAnchorResourceId == resourceId)
                {
                    if (!deferredFound)
                    {
                        deferredResourceId = resourceId;
                        deferredOccSlot = occSlotCandidate;
                        deferredSetupMinutes = setupMinutesCandidate;
                        deferredSetupResolution = setupResolutionCandidate;
                        deferredAdjustedDuration = adjustedDuration;
                        deferredProcessDuration = processDuration;
                        deferredFound = true;
                    }
                    continue;
                }

                var candidateExplicit = explicitlyRanked is not null && explicitlyRanked.Contains(resourceId);
                var candidateOnTime = dueBound == DateTime.MaxValue || occSlotCandidate.End <= dueBound;

                // 评分次序（G3：按期最优先；Priority/显式偏好降为 L4 次键）：
                //   ① 按期 > 不按期；
                //   ② 同为按期：显式偏好/锚点 > 普通；再按 Priority 层；再按完成更早；同刻保留先出现者；
                //   ③ 都不按期：完成更早优先；同刻再按显式偏好、Priority 层。
                var take = false;
                if (!hasBest)
                {
                    take = true;
                }
                else if (candidateOnTime != bestOnTime)
                {
                    take = candidateOnTime;
                }
                else if (candidateOnTime)
                {
                    if (candidateExplicit != bestExplicit) take = candidateExplicit;
                    else if (tier != bestTier!.Value) take = tier < bestTier.Value;
                    else take = occSlotCandidate.End < bestOccSlot.End;
                }
                else
                {
                    if (occSlotCandidate.End != bestOccSlot.End) take = occSlotCandidate.End < bestOccSlot.End;
                    else if (candidateExplicit != bestExplicit) take = candidateExplicit;
                    else take = tier < bestTier!.Value;
                }

                if (!take)
                {
                    continue;
                }

                bestTier = tier;
                bestResourceId = resourceId;
                bestOccSlot = occSlotCandidate;
                bestSetupMinutes = setupMinutesCandidate;
                bestSetupResolution = setupResolutionCandidate;
                bestAdjustedDuration = adjustedDuration;
                bestProcessDuration = processDuration;
                bestOnTime = candidateOnTime;
                bestExplicit = candidateExplicit;
                hasBest = true;

                // 已到下界且按期 ⇒ 不可能再有更早的按期完成，直接收束。
                if (candidateOnTime && occSlotCandidate.End <= earliestStart + minProcessDuration)
                {
                    break;
                }
            }

            // NotAnchor 兜底：其它资源全部排不进时，才允许锚点落地。
            if (!hasBest && deferredFound)
            {
                bestTier = TierOf(deferredResourceId);
                bestResourceId = deferredResourceId;
                bestOccSlot = deferredOccSlot;
                bestSetupMinutes = deferredSetupMinutes;
                bestSetupResolution = deferredSetupResolution;
                bestAdjustedDuration = deferredAdjustedDuration;
                bestProcessDuration = deferredProcessDuration;
                bestOnTime = dueBound == DateTime.MaxValue || deferredOccSlot.End <= dueBound;
                bestExplicit = false;
                hasBest = true;
            }

            if (hasBest)
            {
                // 单独一层作用域：候选循环只产出「胜出方案」，提交动作全部收在这里（无副作用比较 → 单点提交）。
                {
                    long swFwdBook = SolverDiagnostics.HotspotStart();
                    var resourceId = bestResourceId;
                    var occSlot = bestOccSlot;
                    var setupMinutes = bestSetupMinutes;
                    var setupResolution = bestSetupResolution;
                    var adjustedDuration = bestAdjustedDuration;
                    var processDuration = bestProcessDuration;
                    // B.2：Setup 追踪三元组写出（0号位 20260917 回复 §5.1 / §14.3）。
                    // 载体 = 2号位 r13494 落地的 DomainSolveResult.SolveTraceNote；此处只收集，Phase5 统一导出。
                    // 判据：仅写「需说明」的解析结果（ExplanationType 非空 = INITIAL_SETUP_STATE / SETUP_RULE_MISSING_ZERO_FALLBACK /
                    //       DEFAULT_SETUP_FALLBACK）；正常命中（EXACT/DEFAULT/SameProduct）ExplanationType 为 null → 不产 trace，
                    //       避免 10 万 Task 级 trace 体积（与实施包 §19 同源约束）。
                    // ⚠ ReasonCode 位承载的是 ExplanationType（trace 层），**不是**冻结字典 ScheduleExplanationFact.ReasonCode
                    //   （0号位 Q4：决策说明不进 ReasonCode 体系）—— 命名撞域已提请 2号位 改名，未落前在此显式标注。
                    // ⚠ Level 值域归一：SetupOptimizer 填 "INFO"/"WARNING"（全大写），SolveTraceNote.Level 契约为 "Info"/"Warning"/"Error"。
                    // ⚠⚠ 落码前置偏差（2026-09-28 复核，1号位 自记）：1号位 2026-09-24《白天候选配合事项 回执 v1.1》
                    //   §2.3/§2.4 已向 2号位 提请 3 项（`ReasonCode` 是否改名 / `Level` 取值域 / `Key` 语义）并声明
                    //   「三小项一并明确后…同批落两处产出点」。**2号位 尚未答复**，本处属先行落码。
                    //   影响面可控：三项均为字段级 —— 若答复为 §2.3(i) 改名，仅需改 `ReasonCode =` 一行；
                    //   若答复 Level 与 Severity 同域，仅需改 `NormalizeTraceLevel` 映射表；若 Key 语义改为「产出点标识」，仅需改 `Key =`。
                    //   方向（第二层「决策说明」，不进冻结 ReasonCode 字典）已由 0号位 Q4 + 该回执 §2.2 确认，无结构性返工。
                    if (!string.IsNullOrEmpty(setupResolution.ExplanationType))
                    {
                        constraints.TraceNotes.Add(new SolveTraceNote
                        {
                            Key = demand.LogicalDemandKey,
                            ReasonCode = setupResolution.ExplanationType,
                            Message = setupResolution.TraceMessage,
                            Level = NormalizeTraceLevel(setupResolution.TraceLevel)
                        });
                    }

                    // R08（2026-10-29）：本 Task 的 0 分钟 Setup 来自 `InitialState`（`fromMaterialId = null`）时计数一次。
                    //   该分支把「计划期首件（真的没有前产品）」与「有前产品但追溯断链」写成同一结果
                    //   （`SetupOptimizer.cs:222-224`），本计数**只报**「有多少落点走了这条不确定路径」，
                    //   **不声称**其中多少个是真首件 —— 区分这两者需要外部「前状态可信度」标记，已单独出件提请（R08）。
                    if (setupResolution.Outcome == SetupOptimizer.SetupOutcome.InitialState)
                    {
                        SolverDiagnostics.CountSetupInitialStatePlacement();
                    }

                    var setupDuration = TimeSpan.FromMinutes((double)setupMinutes);

                    // Task的PlannedStartTime是加工开始时间（Setup之后）
                    var taskStart = occSlot.Start + setupDuration;
                    // SetupSource 填充：解析命中类型 → 大写 5 值（5号位 值契约统一 20260921）
                    var taskSetupSource = SetupOptimizer.SetupOutcomeToSource(setupResolution.Outcome);
                    scheduledTask = CreateTask(demand, operation, resourceId, taskStart, occSlot.End, adjustedDuration, setupMinutes, constraints, taskSetupSource, batchDraftKey);

                    // 资源占用从Setup开始
                    // 2026-10-08 COW + 有序插入（正排写点；天然追加到末尾 ⇒ 退化为 O(1)）
                    AddOccupancyWindow(resourceOccupancy, occupancyPristine, resourceId, occSlot, occupancyInsertLog);
                    constraints.ProductTimeline.Place(resourceId, occSlot.End, demand.MaterialId, TimelinePlaceSource.Phase2ScheduleB);

                    // 第4轮C2修复：记录该Operation的实际完成时间，供后续工序使用
                    operationEndTimes[operationKey] = occSlot.End;

                    // 第4轮P7修复：如果配置了TransferBatchSize，计算阈值启动时间（P1-02：AllowOverlap 门控 + 冻结 TransferBatchQty 回落）
                    var transferBatch = GetEffectiveTransferBatch(operation, stageOverlap);
                    if (stageOverlap.AllowOverlap && transferBatch.HasValue && transferBatch.Value > 0 && transferBatch.Value < demand.PlannedProcessQty)
                    {
                        // 阈值时间 = 占用开始 + Setup时间 + (转运批量 / PlannedProcessQty) × 加工时长
                        var thresholdRatio = transferBatch.Value / demand.PlannedProcessQty;
                        var thresholdDuration = setupDuration + TimeSpan.FromMinutes((double)(processDuration.TotalMinutes * (double)thresholdRatio));
                        operationThresholdTimes[operationKey] = occSlot.Start + thresholdDuration;
                    }

                    SolverDiagnostics.HotspotEnd(swFwdBook, SolverDiagnostics.Hotspot.ScheduleFwdBookkeep);
                }
            }

            if (scheduledTask == null)
            {
                RecordPhase2Block(constraints, demand.LogicalDemandKey,
                    Phase2BlockCodes.NoSlot,
                    Phase2BlockCodes.NoSlot,
                    // ★ 找槽全失败 = 技术未求解，**不是**产能不足/业务无解的证明（0号位 v2.6 I-07 明文）
                    Phase2BlockEvidence.Technique,
                    "Phase2 出口=P2_NO_SLOT(正排)："
                    + $"Stage='{operation.StageCode}' Op='{operation.OperationCode}' "
                    + $"合格资源 {eligibleResources.Count} 个**全部**排不进"
                    + $"；成因={DescribeNoSlotCause(eligibleResources, demand, operation, constraints, capacityFactorMissingResources)}"
                    + $"；本工序找槽尝试={Math.Max(0, (SolverDiagnostics.LiveCounters?.SlotSearchAttempts ?? 0) - opAttemptBase)} 次"
                    + $"、槽位检索={Math.Max(0, (SolverDiagnostics.LiveCounters?.SlotSearches ?? 0) - opSearchBase)} 次"
                    + $"（Run 累计尝试={SolverDiagnostics.LiveCounters?.SlotSearchAttempts ?? 0}）"
                    // 2026-11-26（M11 案例要求）：补**逐资源最早可容纳时点** —— 原报文只说「全部排不进」，
                    //   无法区分「这一段被占满（等得起）」与「日历没覆盖（等不起）」。只读、不改判定。
                    + $"；逐资源最早可容纳={DescribeEarliestFeasiblePerResource(eligibleResources, demand, operation, constraints, resourceOccupancy, earliestStart)}。");
                return new List<FinalTaskDraft>(); // 排程失败
            }

            tasks.Add(scheduledTask);
        }

        return tasks;
    }

    /// <summary>
    /// 获取物料最早可用时间
    /// 文档：§四 4.6、§十二 Stage overlap
    /// P0-05修复：支持多段Quantity-Time，根据所需数量确定可用时间，并验证总量是否足够
    /// 块4（任务喂任务，方案A）：合并子件完成时间（dynamicMaterialFloor），
    /// 父件的物料最早可用时间 = max(静态到货时间, 子件真实完成时间)。
    /// </summary>
    /// <summary>
    /// 2026-11-03｜**Stage 固定交接等待**（冻结 v2.0 `:17`／合同 v1.1 §五）。正排路径的起点下界，**只抬不降**。
    ///
    /// 口径（逐字取自 `<see cref="DomainSolveRequest.StageHandoffWaitRules"/>` 载体注释）：
    ///   · 命中 = `IsActive == true` **且** `FactoryCode` 全等 **且** `ToStageCode == 当前工序 Stage`
    ///     且 `FromStageCode != 当前 Stage`（A→B 与 B→A 是两条独立规则，方向必须精确）；
    ///   · 基准时间 = **本批内 `FromStageCode` 全部 Task 的最晚 `PlannedEndTime`**（不是只看直接前驱边）；
    ///   · 等待**加一次**，**不按数量/批次大小乘**；不建物流 Task、不借 `StageLeadTimeParam`；
    ///   · 多规则同时命中 ⇒ 取**最晚**的那个（与 `LagTime`／`RoutelessLeadTimePolicy` 同为 max 叠加）。
    ///
    /// `TimeBasis`：
    ///   · `ELAPSED` ⇒ 直接按自然分钟加；
    ///   · `WORK` ⇒ 需「日历级别」把 WORK 分钟折成自然时间。**当前载荷无该信息**（`DomainSolveRequest`
    ///     未携带日历级别、我方也没有 WORK→自然时间的换算工具）⇒ 按合同 v1.1 §五「未指定则出
    ///     `WORK_NO_CALENDAR`」登记诊断，并**不应用**该条等待（**不静默当成 ELAPSED** —— 那会凭猜改变排程）。
    ///     这一条我方**不宣称已达标**，如实留缺口。
    /// </summary>
    internal DateTime ApplyStageHandoffWait(
        DateTime earliestStart,
        LogicalProductionDemand demand,
        string? toStageCode,
        List<FinalTaskDraft> tasksInBatch,
        ConstraintContext constraints)
    {
        var rules = constraints.Request?.StrategySnapshot?.StageHandoffWaitRules;
        if (rules is null || rules.Count == 0 || string.IsNullOrEmpty(toStageCode))
        {
            return earliestStart;
        }

        // 2026-11-03（纯观测）：规则形状每轮**覆写**（不是累加），便于直接看「这份数据有没有启用规则」。
        SolverDiagnostics.SetStageHandoffRuleShape(rules.Count, rules.Count(r => r is { IsActive: true }));

        var effective = earliestStart;

        foreach (var rule in rules)
        {
            if (rule is null || rule.IsActive != true) continue;
            if (!string.Equals(rule.ToStageCode, toStageCode, StringComparison.Ordinal)) continue;
            if (string.Equals(rule.FromStageCode, toStageCode, StringComparison.Ordinal)) continue;
            // ── 0号位 2026-11-25 v1.3 §3.1 逐字：「**仅有 To 规则不能触发等待或降确定性**」──
            //   ⇒ 判定顺序必须是：**先证本条有真实 From→To 基准**（本批确有 `FromStageCode` 的 Task），
            //     再谈厂键。没有基准 ⇒ 本条**根本不存在交接**，既不加等待、**也不登记未证**。
            //   （修正前：先判厂键 ⇒ 只有 ToStage 命中就会登记 `STAGE_FACTORY_UNVERIFIED` 并降 certainty，
            //     把 168 条合法单 Stage 需求误标为「时间不可信」——这正是 0号位 点名的适用范围误判。）
            DateTime fromStageEnd = DateTime.MinValue;
            foreach (var t in tasksInBatch)
            {
                if (string.Equals(t.StageCode, rule.FromStageCode, StringComparison.Ordinal)
                    && t.PlannedEndTime > fromStageEnd)
                {
                    fromStageEnd = t.PlannedEndTime;
                }
            }

            // 本批没有 FromStage 的 Task ⇒ 无交接可谈（跨批/跨需求的阶段不在此处成链）
            if (fromStageEnd == DateTime.MinValue) continue;

            // 键域 = **当前正在排程的 Stage 的执行厂**（0号位 2026-11-25 Q1 逐字：
            //   「以当前正在排程的 Stage 为准……不使用 Demand.FactoryCode、根订单厂或任意上下游 Stage 厂」）。
            //   来源 = 逐需求链定义的 `StageFactoryCode`（`StageDict.FactoryCode` 权威映射）。
            //   ⚠ 0号位 2026-11-25 v1.2 §3 逐字：「**不能缺值回 `Demand.FactoryCode`**。r14421 的
            //     回退分支**必须撤除**；缺权威厂应暴露技术未证……不捏造可用时间或全域误阻。」
            //     ⇒ **确有真实交接**而取不到权威厂 = 判定不了本条是否命中 ⇒ 该条等待**不应用**
            //       （既不加也不减）、**不回退需求厂**，并就地登记「该需求该 Stage 的需用时间不可信」。
            //   仍**不得**用资源厂代码反推（同字段注释明令禁止）。
            var ruleFactoryKey = StageHandoffFactoryKey.Resolve(
                constraints.StageFactoryByDemandStage, demand, rule.ToStageCode);
            if (ruleFactoryKey is null)
            {
                RecordStageHandoffFactoryUnverified(demand, rule, constraints);
                continue;
            }
            if (!string.Equals(rule.FactoryCode, ruleFactoryKey, StringComparison.Ordinal)) continue;

            SolverDiagnostics.CountStageHandoffMatched();

            if (rule.TimeBasis == StageHandoffTimeBasis.WORK)
            {
                // ── 2026-11-25（0号位 v1.3 §4.3 / AE-006）：WORK 基准**按合法有效窗口推进** ──
                //   逐字：「真正有向 Stage 对、当前 Stage 厂、认证有效规则、整批最后必要完成为基准，
                //   WORK 按合法有效窗口推进，ELAPSED 自然分钟，**单次应用**，禁止与 Stage LT/跨厂物流 LT 重复。
                //   缺真实窗局部未证/阻断，**不把 WORK 静默当 0/ELAPSED**」。
                //   ⇒ 复用 `TryAdvanceByWorkHours`（与 Stage 提前期**同一个**窗口消费器，不另立第二套），
                //     WORK 分钟先折成小时，从 FromStage 最晚结束起在该 Stage 的合法窗口内推进。
                var workHours = rule.WaitMinutes / 60m;
                if (!StageTimingNodeBuilder.TryAdvanceByWorkHours(
                        constraints.Request!, demand, rule.ToStageCode!, fromStageEnd, workHours,
                        out var workEnd, out _, isLeadTimeOnly: false,
                        stageFactoryIdByDemandStage: constraints.StageFactoryIdByDemandStage))
                {
                    // 缺合法窗口 ⇒ **不应用**（不静默当 0 或 ELAPSED），保留既有留痕。
                    SolverDiagnostics.CountStageHandoffSkippedWork();
                    RecordHandoffWorkNoCalendar(demand, rule, constraints);
                    continue;
                }

                if (workEnd > effective)
                {
                    effective = workEnd;
                    SolverDiagnostics.CountStageHandoffApplied(rule.WaitMinutes);
                }
                continue;
            }

            var candidate = fromStageEnd.AddMinutes(rule.WaitMinutes);
            if (candidate > effective)
            {
                effective = candidate;
                SolverDiagnostics.CountStageHandoffApplied(rule.WaitMinutes);
            }
        }

        return effective;
    }

    /// <summary>
    /// 2026-11-25（0号位 v1.2 §3）｜**缺权威 Stage 执行厂 ⇒ 判定不了规则是否命中**，就地留痕。
    ///
    /// <para>逐字依据：「`StageCode→StageDict.FactoryCode` 权威取得……**不能缺值回 `Demand.FactoryCode`**。
    ///   r14421 的回退分支**必须撤除**；缺权威厂应暴露技术未证并阻断受影响需用时间/份额，
    ///   不捏造可用时间或全域误阻。」</para>
    ///
    /// <para>【本方法做什么/不做什么】</para>
    /// <list type="bullet">
    ///   <item>**不**改排程结果以外的任何判定：该条等待不应用（既不加也不减）；</item>
    ///   <item>**不**回退需求厂、**不**用资源厂反推、**不**截 StageCode 前缀；</item>
    ///   <item>把「该需求 × 该 Stage 的需用时间**不可信**」写进追溯（每条只写一次）；
    ///     同一判据在 <see cref="StageTimingNodeBuilder"/> 侧驱动 `CompletionTimeCertain=false`。</item>
    /// </list>
    ///
    /// <para>⚠ 为什么**不**直接判该需求未排：老载荷（`StageChainDefinitions` 为空）下全域都取不到厂，
    ///   硬阻断会变成 0号位 明令禁止的「**全域误阻**」。本方法只收缩「可声称的时间」，不收缩「能否排」。</para>
    /// </summary>
    private void RecordStageHandoffFactoryUnverified(
        LogicalProductionDemand demand,
        StageHandoffWaitRule rule,
        ConstraintContext constraints)
    {
        var key = $"{demand.LogicalDemandKey}|{rule.ToStageCode}";
        if (!_handoffFactoryUnverifiedKeys.Add(key)) return;

        constraints.TraceNotes.Add(new SolveTraceNote
        {
            Key = demand.LogicalDemandKey ?? string.Empty,
            ReasonCode = "STAGE_FACTORY_UNVERIFIED",
            Level = "Warning",
            Message = $"Stage 交接等待规则 `{rule.FromStageCode}→{rule.ToStageCode}`（规则厂={rule.FactoryCode}，"
                      + $"等待 {rule.WaitMinutes} 分钟）**无法判定是否命中本需求**："
                      + $"该 Stage 的权威执行厂（`StageDict.StageCode→FactoryCode`）在本次载荷中取不到"
                      + $"（`StageChainDefinitions[].Stages[].StageFactoryCode` 缺失/未投影）。"
                      + "按 0号位 2026-11-25 Q1：**不回退 `Demand.FactoryCode`**、不猜厂；"
                      + "该条等待**未应用**（不加也不减），本需求该 Stage 的需用时间**不可信**"
                      + "（`CompletionTimeCertain=false`）。待 2号位 下发含执行厂的链定义后重算。"
        });
    }

    /// <summary>
    /// 2026-11-03｜`WORK` 基准缺日历级别 ⇒ 登记 `WORK_NO_CALENDAR`（每条规则 × 每个需求**只写一次**）。
    /// 属**决策说明层**码，不进冻结 15 码（先例：`P2_ROUTING_CYCLE`）。
    /// </summary>
    private void RecordHandoffWorkNoCalendar(
        LogicalProductionDemand demand,
        StageHandoffWaitRule rule,
        ConstraintContext constraints)
    {
        var key = $"{demand.LogicalDemandKey}|{rule.FactoryCode}|{rule.FromStageCode}->{rule.ToStageCode}";
        if (!_handoffWorkNoCalendarKeys.Add(key)) return;

        constraints.TraceNotes.Add(new SolveTraceNote
        {
            Key = demand.LogicalDemandKey ?? string.Empty,
            ReasonCode = "WORK_NO_CALENDAR",
            Level = "Warning",
            Message = $"Stage 交接等待规则 `{rule.FromStageCode}→{rule.ToStageCode}`（厂={rule.FactoryCode}）"
                      + $"基准为 WORK，需日历级别把 {rule.WaitMinutes} 工作分钟折算为自然时间；"
                      + "当前载荷未携带日历级别，**该条等待未应用**（不静默按 ELAPSED 处理）。"
        });
    }

    private DateTime GetMaterialEarliestTime(
        long allocationSequence,
        decimal requiredQuantity,
        ConstraintContext constraints,
        DateTime planningStart,
        DateTime dynamicMaterialFloor,
        out bool isSufficient)
    {
        isSufficient = true;

        DateTime staticEarliest;

        if (constraints.MaterialAvailability.TryGetValue(allocationSequence, out var segments) && segments.Count > 0)
        {
            // ── 0号位 v1.5（2026-11-19）：时间未定 ≠ 当前可用，也不是计划期末可用 ──
            //   2号位 对 WIP/PI/PO 等发 `TimeBasis=UNRESOLVED`（`AvailableTime` 只是**计划期末保守上界**），
            //   对无 link 的 SH 发 `SH_TIME_UNRESOLVED`。这些切片的真实可用时点**只能由 Solver 排出的子件 Task 推导**
            //   （= `dynamicMaterialFloor`）。⇒ 本处把它们的时间换成该下界；下界不可得 ⇒ **显式判不足**，
            //   不得把上界当最早可用、也不得静默当齐料（v1.5 §三.1）。
            DateTime EffectiveTime(MaterialAvailabilitySegment s)
                => s.NeedsTaskDerivedTime
                    ? (dynamicMaterialFloor > DateTime.MinValue ? dynamicMaterialFloor : DateTime.MaxValue)
                    : s.AvailableTime;

            // P0-05修复：累计可用数量，找到满足需求数量的最早时间
            decimal accumulated = 0m;
            foreach (var segment in segments.OrderBy(EffectiveTime))
            {
                accumulated += segment.Quantity;
                if (accumulated >= requiredQuantity)
                {
                    var effective = EffectiveTime(segment);
                    if (effective == DateTime.MaxValue)
                    {
                        // 只能靠「时间未定且无任务下界」的切片满足 ⇒ 显式不足（缺边不得假齐套）
                        isSufficient = false;
                        staticEarliest = planningStart;
                        return staticEarliest > dynamicMaterialFloor ? staticEarliest : dynamicMaterialFloor;
                    }
                    staticEarliest = effective;
                    return staticEarliest > dynamicMaterialFloor ? staticEarliest : dynamicMaterialFloor;
                }
            }

            // P0-05修复：所有段累计仍不足需求量，标记不足并返回最后一段时间
            isSufficient = false;
            staticEarliest = segments.Max(EffectiveTime);
            if (staticEarliest == DateTime.MaxValue)
                staticEarliest = planningStart;
            return staticEarliest > dynamicMaterialFloor ? staticEarliest : dynamicMaterialFloor;
        }

        // 无静态物料约束：直接用动态下界（无子件时 dynamicMaterialFloor 为 MinValue，等价于 planningStart）
        staticEarliest = planningStart;
        return staticEarliest > dynamicMaterialFloor ? staticEarliest : dynamicMaterialFloor;
    }

    /// <summary>
    /// 获取工序的合格资源列表（按优先级排序）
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
    /// P1-11：软偏好资源优先——在合法资源集内把偏好资源排最前、FallbackResourceId 次之，
    /// 其余保持原顺序。软偏好不改变合法性（非硬锁），偏好资源不可用时自然回落。
    ///
    /// v1.6 §1号位新增/替换实施要求（`:27`）：新增契约字段 `PreferredResourceCode?`（业务编码）为**软偏好**。
    /// 消费口径（0号位 2026-10-07 裁决 §六 授权落地）：
    ///   · Code 非空且经 <c>ResourceIdsByCode</c> 反查到 ResourceId ⇒ 以该 ResourceId 为软偏好首选；
    ///   · Code 为空 / 反查不到 / 反查到的 ResourceId 不在合法资源集内 ⇒ **回落** `PreferredResourceId`；
    ///   · **不得 Hard Lock**（Q-1 明文）：偏好资源不可用时不失败，按原顺序继续找槽。
    ///
    /// **P1-02（0号位 2026-10-07 (5).md）作用域收窄**：`PreferredResourceCode` 的语义是
    ///   「上一 ACTIVE Task 的资源」= **当前承接工序的连续性偏好**，不是「整条 Route 的设备偏好」。
    ///   原实现把它对每个 Operation 都调用，等于把连续性偏好扩散到后续全部工序。
    ///   现收窄为：**仅作用于 Continuation Slice 的 StartOperation（当前承接工序）**；
    ///   承接工序身份与当前工序不一致时**不施加任何偏好**。
    ///
    /// **P1-02 身份升维（0号位 2026-10-07《未命名的Markdown文件 (7).md》反证 ⑨）**：
    ///   承接工序身份 = **`(StageCode, OperationCode)`**，不是 `OperationCode` 单键。
    ///   依据 0号位 2026-09-29 裁决 §5.3（节点身份 = `(StageCode, OperationCode)`；2号位 实测 117 个物料
    ///   **同码跨 Stage**）：同一 Route 内 `OP10` 可同时出现在 STAGE1 与 STAGE2，仅按 OperationCode 比较
    ///   会把**非承接工序**的同名工序也判为承接工序 ⇒ 软偏好扩散到它（反证 ⑨ 所指缺陷）。
    ///   `demand.StartStageCode` 为空（2号位 未回填）时**不按 Stage 设闸**（只比 OperationCode），零回归。
    ///   （非连续份额 / 未提供 currentOperationCode ⇒ 维持原行为，零回归。）
    ///
    /// **P1-01**：本函数为 Phase2/Phase4 **统一纯函数**，Phase4 不再自带只认 Id 的旧版
    ///   （旧版完全不看 `PreferredResourceCode`，Phase4 局部修复会丢弃 Code 偏好）。
    /// </summary>
    internal static List<int> OrderResourcesByPreference(
        LogicalProductionDemand demand,
        List<int> eligibleResources,
        ConstraintContext constraints,
        string? currentOperationCode = null,
        string? currentStageCode = null)
    {
        // ── 2026-10-28｜R06 动态瓶颈：先按瓶颈策略调整**候选顺序**（Auto ⇒ 逐元素原样）──
        //   0号位《01_正式回复1号位_R04秒转分钟唯一装配_WAIT_ONLY_AUTO与R06本地先修…》§1-R06：
        //   「Phase3 仅诊断不等于瓶颈策略进入 Phase1/2/4 … 证明四个 Mode 如何影响合法选择」。
        //   只动顺序、不增删候选、不碰任何硬约束 ⇒ 合法性不变；Phase2 正/倒排与 Phase4 修三处共用本函数。
        var candidates = ApplyBottleneckOrdering(eligibleResources, constraints);

        // P1-02：连续份额的软偏好只对「当前承接工序」生效，不得扩散到后续整条 Route。
        //   身份 = (StageCode, OperationCode)；StartStageCode 为空时不设 Stage 闸（零回归）。
        if (demand.IsContinuation
            && currentOperationCode is not null
            && (!string.Equals(currentOperationCode, demand.StartOperationCode, StringComparison.Ordinal)
                || (!string.IsNullOrEmpty(demand.StartStageCode)
                    && !string.Equals(currentStageCode, demand.StartStageCode, StringComparison.Ordinal))))
        {
            return candidates;
        }

        // Code 优先，反查不到则回落 Id（Code 为空串不算合法业务编码，与 RouteCode 同口径）
        int? preferred = null;
        if (!string.IsNullOrEmpty(demand.PreferredResourceCode) &&
            constraints.ResourceIdsByCode.TryGetValue(demand.PreferredResourceCode!, out var byCode))
        {
            preferred = byCode;
        }
        preferred ??= demand.PreferredResourceId;

        if (preferred == null && demand.FallbackResourceId == null)
        {
            return candidates;
        }

        var ordered = new List<int>(candidates.Count);

        if (preferred is int preferredId && candidates.Contains(preferredId))
        {
            ordered.Add(preferredId);
        }

        if (demand.FallbackResourceId is int fallback
            && fallback != preferred
            && candidates.Contains(fallback))
        {
            ordered.Add(fallback);
        }

        foreach (var resourceId in candidates)
        {
            if (!ordered.Contains(resourceId))
            {
                ordered.Add(resourceId);
            }
        }

        return ordered;
    }

    /// <summary>
    /// **R06 动态瓶颈｜候选资源排序**（2026-10-28 落地，0号位 本 Revision 件 §1-R06 授权本地先修）。
    ///
    /// 只用**既有输入**：冻结策略的 <c>BottleneckMode</c> + <c>AnchorResourceCode</c>（Phase1 已反查成
    /// <see cref="ConstraintContext.BottleneckAnchorResourceId"/>）、Operation 资源资格（本入参就是合格集）、
    /// 以及「有没有需求排得上它」的静态负荷代理（<see cref="ConstraintContext.ResourcesWithStaticLoad"/>）。
    ///
    /// 四模式语义（**只调顺序，不增删候选** ⇒ 任何硬约束都不受影响）：
    ///   · `Auto`         — **不动**（锚点编码在 Auto 下按冻结字段口径本就忽略 ⇒ 逐元素零回归）；
    ///   · `ForceAnchor`  — 锚点在合格集内 ⇒ **无条件排最前**（锚点是既定专用/瓶颈设备，优先压上去）；
    ///   · `PreferAnchor` — 锚点在合格集内**且**静态负荷代理为真 ⇒ 排最前；否则**回落 Auto 顺序**
    ///                      （对齐冻结注释「锚点有负荷时优先入，无负荷回退 Auto 动态识别」）；
    ///   · `NotAnchor`    — 锚点在合格集内 ⇒ **排最后**（不作瓶颈 ⇒ 不主动挤占；**不**从合格集移除）。
    ///
    /// ⚠ 与「需求级软偏好」（`PreferredResourceCode` / `PreferredResourceId` / `FallbackResourceId`）的优先级：
    ///   需求级显式偏好**更高** —— 调用方先拿到本函数的顺序，再把显式偏好提到最前 ⇒ 两者冲突时以需求级为准。
    /// ⚠ `PreferAnchor` 的「有负荷」是**排程前静态代理**（真实利用率要 Phase2 排完才算得出），只用于排序取舍，
    ///   **不参与**可行性判定；缺口已登记（见 <see cref="ConstraintContext.ResourcesWithStaticLoad"/> 注释）。
    /// </summary>
    private static List<int> ApplyBottleneckOrdering(List<int> eligibleResources, ConstraintContext constraints)
    {
        var mode = constraints.BottleneckMode;
        if (mode == DynamicBottleneckMode.Auto
            || constraints.BottleneckAnchorResourceId is not int anchor
            || eligibleResources.Count < 2
            || !eligibleResources.Contains(anchor))
        {
            // Auto / 未指定锚点 / 反查不到 / 候选不足两个 / 锚点不在合格集 ⇒ 一律不干预。
            return eligibleResources;
        }

        if (mode == DynamicBottleneckMode.NotAnchor)
        {
            var anchorLast = new List<int>(eligibleResources.Count);
            foreach (var resourceId in eligibleResources)
            {
                if (resourceId != anchor)
                {
                    anchorLast.Add(resourceId);
                }
            }
            anchorLast.Add(anchor);
            return anchorLast;
        }

        var anchorFirst = mode == DynamicBottleneckMode.ForceAnchor
                          || (mode == DynamicBottleneckMode.PreferAnchor
                              && constraints.ResourcesWithStaticLoad.Contains(anchor));
        if (!anchorFirst)
        {
            // PreferAnchor 但锚点无静态负荷 ⇒ 回退 Auto 顺序。
            return eligibleResources;
        }

        var ordered = new List<int>(eligibleResources.Count) { anchor };
        foreach (var resourceId in eligibleResources)
        {
            if (resourceId != anchor)
            {
                ordered.Add(resourceId);
            }
        }
        return ordered;
    }

    /// <summary>
    /// 倒排寻找时间槽
    ///
    /// <para>⚠ <b>PV195 跨窗没有做到倒排（2026-10-29）</b>：倒排没有「最后兜底」的落点 ——
    /// 未排下的需求一律由 Phase4 以**正排**方式修复（`TryResourceSwitch` 只调 `FindForwardSlot`，
    /// 见 `PhaseFourLocalRepair.cs` 的批方向登记注释）。若这里挂跨窗，它永远等不到启用开关，
    /// 是死分支；死分支比不做更坏（看着像支持、其实从不生效）。故倒排保持原样。</para>
    /// </summary>
    private TimeWindow? FindBackwardSlot(
        DateTime candidateStart,
        DateTime candidateEnd,
        int resourceId,
        ConstraintContext constraints,
        Dictionary<int, List<TimeWindow>> resourceOccupancy,
        DateTime planningStart,
        DateTime earliestAllowed)
    {
        // 性能计数（§九「SlotSearch 次数」）：倒排找槽。
        SolverDiagnostics.CountSlotSearch();
        // 2026-10-25（2号位 §4.3-2）：找槽**尝试**计数（本方法入口一次，口径与正排一致）。
        SolverDiagnostics.CountSlotSearchAttempt(_diag);
        long swSlot = SolverDiagnostics.HotspotStart();

        var candidate = new TimeWindow(candidateStart, candidateEnd);

        // ── 2026-12-02（K07 生产候选适配器，v2.8 §2.2）：倒排受控入口 ──
        //   Off / Forward ⇒ 保持原判据逐字不变（日历 → 占用 两段短路）。
        //   Both ⇒ 判据统一到 `K07SlotAdapter.VerifyWindow`；旧判据只作比对计数（无副作用）。
        if (_k07AdapterMode != K07AdapterMode.Both)
        {
            // 检查日历约束
            if (!IsWithinCalendar(candidate, resourceId, constraints))
            {
                SolverDiagnostics.HotspotEnd(swSlot, SolverDiagnostics.Hotspot.SlotSearch);
                return null;
            }

            // 检查资源占用冲突
            if (HasConflict(candidate, resourceId, resourceOccupancy))
            {
                SolverDiagnostics.HotspotEnd(swSlot, SolverDiagnostics.Hotspot.SlotSearch);
                return null;
            }

            SolverDiagnostics.HotspotEnd(swSlot, SolverDiagnostics.Hotspot.SlotSearch);
            return candidate;
        }

        var legacyLegal = IsWithinCalendar(candidate, resourceId, constraints)
                          && !HasConflict(candidate, resourceId, resourceOccupancy);

        // ── 2026-12-04（0号位 v2.16 §K07「正倒多候选 / 倒排 Verify 仍只作诊断」）──
        //   旧口径只对**给定窗**复核：窗被占 ⇒ 判不可行（倒排一次都不往前找）。
        //   现在：给定窗不合法时，由统一原语在 [earliestAllowed, candidateEnd] 内继续找
        //   **最晚**合法槽；给定窗本身合法时保持原窗口（不动既有结果）。
        var adapterCal = constraints.ResourceCalendars.TryGetValue(resourceId, out var cal0) ? cal0 : null;
        var adapterOcc = resourceOccupancy.TryGetValue(resourceId, out var occ0) ? occ0 : null;

        K07AdapterOutcome adapterOutcome;
        if (legacyLegal)
        {
            adapterOutcome = new K07AdapterOutcome
            {
                Outcome = SlotOutcome.Legal,
                Slot = candidate,
                Evidence = "给定窗经旧判据复核合法（未触发倒排前移）"
            };
        }
        else
        {
            adapterOutcome = adapterCal is null || adapterCal.Count == 0
                ? new K07AdapterOutcome
                {
                    Outcome = SlotOutcome.NoCalendar,
                    Slot = null,
                    Evidence = "该资源无任何合法日历窗 ⇒ 输入硬阻断"
                }
                : K07SlotAdapter.LocateBackward(
                    candidateEnd, candidateEnd - candidateStart, earliestAllowed,
                    resourceId, adapterCal, adapterOcc);
        }

        _k07Adapter!.RecordBackward(legacyLegal, adapterOutcome);

        SolverDiagnostics.HotspotEnd(swSlot, SolverDiagnostics.Hotspot.SlotSearch);
        return adapterOutcome.Slot;
    }

    /// <summary>
    /// 2026-10-25（2号位《PV195 零任务定位》§4.3-1）：把「合格资源全部排不进」拆成**三种成因**的正文。
    ///   ① **单窗容不下** —— 每个有系数的合格资源，它自己算出的时长都长于它**最长**的日历窗
    ///      ⇒ 正排在 `windowEnd - windowStart &lt; duration` 处就 `continue` 掉，连一次空闲扫描都发不起来
    ///      （这正是 PV195：2,898.56 分钟 vs 最长窗 540 分钟）；
    ///   ② **窗够长但无空档** —— 发起过找槽/扫描，但窗内已被占用；
    ///   ③ **全部缺 CapacityFactor** —— 所有合格资源都算不出时长。
    /// 判据全部取自**本次失败路径**的实测读数，不猜；**纯观测**：不改判定、不改返回值、不新增任何码。
    /// </summary>
    /// <summary>
    /// 2026-11-26（0号位《未排案例分类总表》M11-CASE-212800 / 213355「`P2_NO_SLOT` **没有**给出
    ///   『最早可排时刻』——这是可补的」）：在 NO_SLOT 失败正文里补**逐资源的最早可容纳时点**。
    ///
    /// <para><b>为什么这件事能答</b>：原报文只说「N 个合格资源全部排不进」，读的人无法区分
    ///   「该资源这一段被占满」与「该资源日历根本没覆盖到」——前者等得起，后者等不起。
    ///   本方法对每个合格资源单独回答：<b>在不跨日历窗的前提下</b>，它最早什么时候能完整容纳本工序。</para>
    ///
    /// <para><b>为什么不能更远（诚实边界）</b>：Phase2 **不做跨日历窗**（跨窗只在 Phase4
    ///   「常规修复 0 Task」后重试一次，见 `DescribeNoSlotCause` 内的更正注释）。
    ///   因此「需跨窗」的资源在这里**给不出**一个窗内的时刻 —— 本方法如实写「需跨窗 + 日历末端」，
    ///   **不编造**一个超出日历的时间。</para>
    ///
    /// <para><b>只读、只在失败出口调用</b>：不进热路径；不改任何判定与数量。</para>
    /// </summary>
    /// <param name="earliestStart">本工序的可用起点下界（与找槽同一入参，保证口径一致）。</param>
    /// <param name="maxListed">最多列几个资源（防止 15 个资源把报文撑爆），超出部分只报个数。</param>
    private string DescribeEarliestFeasiblePerResource(
        List<int> eligibleResources,
        LogicalProductionDemand demand,
        OperationNode operation,
        ConstraintContext constraints,
        Dictionary<int, List<TimeWindow>> resourceOccupancy,
        DateTime earliestStart,
        int maxListed = 8)
    {
        var parts = new List<string>();
        var listed = 0;
        foreach (var resourceId in eligibleResources)
        {
            if (listed >= maxListed)
            {
                parts.Add($"…（共 {eligibleResources.Count} 个合格资源，仅列前 {maxListed}）");
                break;
            }

            var capacityFactor = GetCapacityFactor(demand.MaterialId, operation, resourceId, constraints);
            if (capacityFactor is null || capacityFactor <= 0)
            {
                parts.Add($"{resourceId}=缺系数");
                listed++;
                continue;
            }

            var needMinutes = (double)(operation.StandardDuration * demand.PlannedProcessQty / capacityFactor.Value);
            var need = TimeSpan.FromMinutes(needMinutes);

            if (!constraints.ResourceCalendars.TryGetValue(resourceId, out var cal) || cal.Count == 0)
            {
                parts.Add($"{resourceId}=无日历窗");
                listed++;
                continue;
            }

            var earliest = EarliestFeasibleStart(earliestStart, need, resourceId, resourceOccupancy, constraints);
            if (earliest.HasValue)
            {
                parts.Add($"{resourceId}=最早 {earliest.Value:yyyy-MM-dd HH:mm:ss}");
                listed++;
                continue;
            }

            // 窗内装不下 ⇒ 区分「时长超过所有窗（需跨窗）」与「窗够长但被占用到日历末端」。
            var longest = TimeSpan.Zero;
            foreach (var w in cal)
            {
                var len = w.End - w.Start;
                if (len > longest) longest = len;
            }

            var calEnd = cal[cal.Count - 1].End;
            foreach (var w in cal)
            {
                if (w.End > calEnd) calEnd = w.End;
            }

            parts.Add(longest < need
                ? $"{resourceId}=需跨窗（需 {needMinutes:0.##} 分钟 > 最长窗 {longest.TotalMinutes:0.##} 分钟），日历末端 {calEnd:yyyy-MM-dd HH:mm:ss}"
                : $"{resourceId}=窗内已被占满至日历末端 {calEnd:yyyy-MM-dd HH:mm:ss}");

            listed++;
        }

        return parts.Count == 0 ? "（无）" : string.Join("；", parts);
    }

    /// <summary>
    /// 在**单个日历窗内**求该资源最早能完整容纳 <paramref name="duration"/> 的起点（不跨窗）。
    /// 返回 null ⇒ 全部日历窗内都装不下（要么窗太短，要么被占用占满）。
    ///
    /// <para>不变式沿用 `AddOccupancyWindow`：占用表按 `Start` 升序；日历表由
    ///   `PhaseOneConstraintBuilder.BuildResourceCalendars` 建表时已 `OrderBy(Start)`。</para>
    /// </summary>
    private static DateTime? EarliestFeasibleStart(
        DateTime from,
        TimeSpan duration,
        int resourceId,
        Dictionary<int, List<TimeWindow>> resourceOccupancy,
        ConstraintContext constraints)
    {
        if (!constraints.ResourceCalendars.TryGetValue(resourceId, out var cal) || cal.Count == 0) return null;
        if (duration <= TimeSpan.Zero) return null;

        resourceOccupancy.TryGetValue(resourceId, out var occ);

        foreach (var w in cal)
        {
            if (w.End <= from) continue;

            var cursor = w.Start > from ? w.Start : from;
            var latestStartInWindow = w.End - duration;      // 起点必须 ≤ 它，否则跨窗
            if (latestStartInWindow < cursor) continue;      // 这个窗本身装不下

            if (occ is { Count: > 0 })
            {
                var advanced = true;
                while (advanced && cursor <= latestStartInWindow)
                {
                    advanced = false;
                    foreach (var b in occ)
                    {
                        if (b.End <= cursor) continue;                    // 完全在游标之前
                        if (b.Start >= cursor + duration) break;           // 已能找到空档（表有序）
                        if (b.Start > latestStartInWindow) break;          // 超出本窗可用段
                        cursor = b.End;                                    // 撞占用 ⇒ 跳到它结束
                        advanced = true;
                        break;
                    }
                }
            }

            if (cursor <= latestStartInWindow) return cursor;
        }

        return null;
    }

    private string DescribeNoSlotCause(
        List<int> eligibleResources,
        LogicalProductionDemand demand,
        OperationNode operation,
        ConstraintContext constraints,
        int capacityFactorMissingResources)
    {
        var usable = eligibleResources.Count - capacityFactorMissingResources;
        if (usable <= 0)
        {
            return $"③全部缺 CapacityFactor／系数≤0（{capacityFactorMissingResources}/{eligibleResources.Count} 个合格资源算不出时长）";
        }

        var tooShort = CountResourcesTooShortForSingleWindow(
            eligibleResources, demand, operation, constraints,
            out var longestWindowMinutes, out var maxNeededMinutes);

        if (tooShort >= usable)
        {
            // 全部资源「一个窗都没有」时最长窗为 0，别把它写成「最长窗 0 分钟 < 需 xxx」那种误导句。
            if (longestWindowMinutes <= 0d)
            {
                return $"①无可用日历窗（{tooShort} 个有系数的资源一个日历窗都没有，本工序需 {maxNeededMinutes:0.##} 分钟）";
            }

            // ── 2026-11-20 更正（本号位 实测）：**Phase2 根本不做跨窗**，旧文案「已按跨日历窗重试」是假话 ──
            //   事实：跨日历窗（`CrossWindowSlotLocator`）只在 **Phase4** 「常规修复一个 Task 都没排出」
            //   之后临时置 `AllowCrossWindowSlot=true` 重试**一次**（见 `PhaseFourLocalRepair` 同名注释），
            //   Phase2 的 `FindForwardSlot` **末尾没有**跨窗分支。
            //   本行仍属**Phase2 的失败正文**，只能如实写「单窗装不下 ⇒ 交 Phase4 跨窗兜底」，
            //   不得再宣称已经重试过（会把「Phase4 没兜住」误报成「日历总覆盖不足」）。
            return "①单窗装不下（交 Phase4 跨窗兜底）："
                   + $"{tooShort} 个有系数的资源，其**最长**日历窗 {longestWindowMinutes:0.##} 分钟"
                   + $" < 本工序最长需 {maxNeededMinutes:0.##} 分钟"
                   + "；Phase2 不做跨窗，跨日历窗只在 Phase4『常规修复 0 Task』后重试一次 —— "
                   + "若随后仍无 Task，见 Phase4 的 `PHASE4_NO_TASK_AFTER_REPAIR` 明细";
        }

        return "②日历窗够长但窗内无空档（"
               + $"{usable} 个有系数的资源中 {usable - tooShort} 个窗长足够，仍排不进）";
    }

    /// <summary>
    /// 2026-10-25（2号位《PV195 零任务定位》§4.3-1）：统计「**所有日历窗都短于该资源上本工序时长**」的
    /// 合格资源数，并给出「最长的日历窗」与「最大的工序需求时长」（分钟）。
    ///   · 只在**槽位失败出口**调用 ⇒ 不进热路径；
    ///   · 每个资源的时长按**它自己的** `CapacityFactor` 算；缺系数/系数≤0 的由调用方单独计数，本方法跳过；
    ///   · 无日历的资源按「一个窗都没有」计入，与「装不下」同档。
    /// </summary>
    private int CountResourcesTooShortForSingleWindow(
        List<int> eligibleResources,
        LogicalProductionDemand demand,
        OperationNode operation,
        ConstraintContext constraints,
        out double longestWindowMinutes,
        out double maxNeededMinutes)
    {
        longestWindowMinutes = 0d;
        maxNeededMinutes = 0d;
        var tooShort = 0;

        foreach (var resourceId in eligibleResources)
        {
            var capacityFactor = GetCapacityFactor(demand.MaterialId, operation, resourceId, constraints);
            if (capacityFactor is null || capacityFactor <= 0) continue;

            var needed = (double)(operation.StandardDuration * demand.PlannedProcessQty / capacityFactor.Value);
            if (needed > maxNeededMinutes) maxNeededMinutes = needed;

            if (!constraints.ResourceCalendars.TryGetValue(resourceId, out var calendar) || calendar.Count == 0)
            {
                tooShort++;
                continue;
            }

            var longest = 0d;
            foreach (var window in calendar)
            {
                var length = (window.End - window.Start).TotalMinutes;
                if (length > longest) longest = length;
            }
            if (longest > longestWindowMinutes) longestWindowMinutes = longest;
            if (longest < needed) tooShort++;
        }

        return tooShort;
    }

    /// <summary>
    /// 正排寻找时间槽
    /// </summary>
    private TimeWindow? FindForwardSlot(
        DateTime earliestStart,
        TimeSpan duration,
        int resourceId,
        ConstraintContext constraints,
        Dictionary<int, List<TimeWindow>> resourceOccupancy,
        DateTime planningEnd)
    {
        // 2026-10-20 九次定位：本方法全程（日历遍历 + 逐窗 FindFirstAvailableSlot）。纯观测。
        //   第五刀后「每次调用都 OrderBy 日历」已消除（见 _calendarAscendingCache），本槽不再含排序成本。
        long swFfs = SolverDiagnostics.HotspotStart();
        // 2026-10-25（2号位 §4.3-2）：找槽**尝试**计数（正排入口一次）。
        //   ⚠ 与 `SlotSearches` 不是一回事：后者在本方法里**只在**某个窗够长、真进 `FindFirstAvailableSlot` 时才加 1
        //   ⇒ 「时长 > 所有窗」时它会一直是 0，看上去像「根本没找」。
        SolverDiagnostics.CountSlotSearchAttempt(_diag);

        // ── 2026-11-26（0号位 v1.8 §1）：**资源未知 / 引用坏 / 占用未装载 ⇒ 不得以空字典放行** ──
        //   0号位 逐字：「仅确证合法资源且占用状态已完整装载的空集合可视空；资源未知 / 引用坏 / 占用未装载
        //   不能以空字典放行」。
        //   区分三情形（判据见 `ConstraintContext.DefinedResourceIds` 注释）：
        //     ① 已定义 + 占用表有键 + 表空 ⇒ **合法空集**（唯一允许放行的空字典）；
        //     ② 不在 `Resources` 里        ⇒ 引用坏/资源未知 ⇒ 拒绝；
        //     ③ 已定义但占用表无键        ⇒ 占用未装载   ⇒ 拒绝。
        //   ⚠ **开关是 `ResourcesPayloadPresent`，不是 `DefinedResourceIds.Count > 0`**（r14490，0号位 v1.13 复核）：
        //     旧写法把「显式下发空 `Resources`（= 漏装）」与「压根没下发 `Resources`（= 旧夹具）」混成一件事，
        //     两者都静默 fail-open ⇒ 0号位 点名「空 Resources 整体退回旧行为」。
        //     现在：`Resources == null` ⇒ 不启用（没有事实可判）；`Resources == []` ⇒ **启用**（漏装必须逐个拒绝）。
        //   ⇒ 「局部未排 + 留痕」，**不让一个坏资源无证打挂整轮**（v1.7 §4 P0-3 同向）。
        if (constraints.ResourcesPayloadPresent)
        {
            if (!constraints.DefinedResourceIds.Contains(resourceId))
            {
                SolverDiagnostics.CountUnknownResourceRefusal();
                SolverDiagnostics.HotspotEnd(swFfs, SolverDiagnostics.Hotspot.FindForwardSlot);
                return null;
            }

            if (!resourceOccupancy.ContainsKey(resourceId))
            {
                // Phase2 占用表由 `InitializeResourceOccupancy` 按 `Resources` 逐资源建键
                // ⇒ 「已定义却无键」只可能是装载环节漏了这个资源，**不能**当成「没有占用」。
                SolverDiagnostics.CountResourceOccupancyUnloadedRefusal();
                SolverDiagnostics.HotspotEnd(swFfs, SolverDiagnostics.Hotspot.FindForwardSlot);
                return null;
            }
        }

        // 获取资源日历
        if (!constraints.ResourceCalendars.TryGetValue(resourceId, out var calendar) || calendar.Count == 0)
        {
            // K07 只读探针：旧实现返回 null 后，由统一原语给出「输入硬阻断」的机器可读分类。
            //   **不改变返回值**（下面仍返回 null）。
            _k07Probe?.Probe(resourceId, earliestStart, duration, calendar, null);
            SolverDiagnostics.HotspotEnd(swFfs, SolverDiagnostics.Hotspot.FindForwardSlot);
            return null;
        }

        // 遍历日历窗口
        // 0号位裁决（2026-09-12）：无末期限制 —— PlanningEnd 不是硬上界，
        // 正排不再被 planningEnd 截断，只受资源日历窗口（calWindow.End）约束。
        // planningEnd 参数保留仅为签名一致，不再作为末期硬边界。
        // 2026-10-20 第五刀：改前是 `calendar.OrderBy(w => w.Start)`（每次调用都排一遍 + 分配一次）。
        //   改后取「已验升序」视图：表本来就有序时直接用原表（逐元素相同），乱序才回落原 OrderBy（结果缓存）。
        // ── 2026-10-26 第十三刀：日历窗**跳越**，不再逐个试 ──
        //   旧写法把该资源的每一个日历窗各调一次 `FindFirstAvailableSlot`；资源排满时**每个窗都失败**
        //   ⇒ W 次全量找缝，而 W 在本例约 670。PV190 卡顿实测：3.697e8 次调用 × 1.96 µs = **726 秒**
        //   —— 账全部落在「次数」上，单次成本已无油水（改成二分跳窗反而涨到 2.76 µs，已回滚）。
        //   新写法按「前缀最大 End」判「全局最早可行起点能否被某个窗完整装下」，装不下才推进到下一个窗。
        //   等价性论证与对拍见 `CalendarSlotLocator`；**返回的槽逐值不变**。
        var cal = GetAscendingCalendar(resourceId, calendar);

        // ── 2026-12-02（K07 生产候选适配器，v2.8 §2.2）：正排受控入口 ──
        //   默认 Off ⇒ 下面 `foundInCalendar` 与改前**逐值相同**（先用旧路径算一遍，再按开关决定采用谁）。
        //   Forward/Both ⇒ 采用统一原语结果；旧路径结果只用于比对计数（无副作用）。
        //   ⚠ P2 恒不跨窗（v2.8/0号位 2026-10-29 裁决）：`allowCrossWindow` 固定 false，
        //     跨窗只在 Phase4「常规修复 0 Task」后一次性重试，不在本入口开。
        TimeWindow? legacySlot = CalendarSlotLocator.Locate(
            cal, earliestStart,
            start => FindFirstAvailableSlot(start, duration, resourceId, resourceOccupancy)!.Value);
        TimeWindow? foundInCalendar = legacySlot;

        if (_k07AdapterMode is K07AdapterMode.Forward or K07AdapterMode.Both)
        {
            var adapterOutcome = K07SlotAdapter.LocateForward(
                earliestStart, duration, resourceId, cal,
                resourceOccupancy.TryGetValue(resourceId, out var adapterOcc) ? adapterOcc : null);
            _k07Adapter!.RecordForward(legacySlot, adapterOutcome);
            foundInCalendar = adapterOutcome.Slot;
        }

        // ── PV195 跨窗（2026-10-29）：**不在这里做** ──
        //   实测代价（14:18 全量 Unit）：在 Phase2 无条件兜底跨窗后，6 个既有用例变红 ——
        //   `P0_01`（90 分钟跨两个 60 分钟窗）本该「Phase2 排不下 → Phase4 拆 2×45」，
        //   被跨窗一次整段排下 ⇒ 1 个 Task 而不是 2 个；合批 / 批数选择 / 批血缘同源变形。
        //   结论：**能排下的东西一律不许被跨窗改写**。跨窗只在 Phase4「常规修复一个 Task 都没排出」
        //   之后开 `ConstraintContext.AllowCrossWindowSlot` 重试一次 —— 见
        //   `PhaseFourLocalRepair.RepairUnscheduledDemands` 与 `PhaseFourLocalRepair.FindForwardSlot` 末尾。

        // K07 只读探针（v2.7 §3.2，第一个 P2 接入点）：**只**在旧找槽失败后复核统一原语。
        //   · 旧实现说「没有槽」，统一原语回答「为什么没有」（四类分离）；若原语给出 Legal，
        //     则是一条「旧实现漏找」的可核证差异，供后续接线决策使用。
        //   · 不改变返回值、不改占用、不产 Task。
        if (foundInCalendar is null)
        {
            _k07Probe?.Probe(
                resourceId, earliestStart, duration, cal,
                resourceOccupancy.TryGetValue(resourceId, out var probeOcc) ? probeOcc : null);
        }
        else if (_k07ProbeMode == K07ProbeMode.CompareAll)
        {
            // CompareAll：旧实现成功时也复核，比对起终点是否与统一原语一致（只读，不改返回）。
            _k07Probe?.Probe(
                resourceId, earliestStart, duration, cal,
                resourceOccupancy.TryGetValue(resourceId, out var compareOcc) ? compareOcc : null,
                legacyResult: foundInCalendar);
        }

        SolverDiagnostics.HotspotEnd(swFfs, SolverDiagnostics.Hotspot.FindForwardSlot);
        return foundInCalendar;
    }

    /// <summary>
    /// **K07 P2 接入：把该资源的占用窗补成「带产品身份」的 <see cref="SlotOccupancyEntry"/>**
    /// （0号位 v2.16 §K07「接产品身份、真实前后邻居」）。
    ///
    /// <para>身份来源 = <c>constraints.ProductTimeline</c>（与占用表成对维护：同一 Task 的窗口 `End`
    /// 就是它的 `PlannedEndTime`）。</para>
    ///
    /// <para><b>取不到身份就置 null，不猜</b>：外域阻挡块本无产品；同一 `End` 上有多个不同产品属歧义
    /// ⇒ 统一原语对该侧判 `SetupUnverified`（非法），调用方按 fail-closed 处理。
    /// 宁可这一台排不进（留痕 `SetupUnverified`），也不提交一个说不清来源的 Setup。</para>
    ///
    /// <para>只在 <c>_k07AdapterMode != Off</c> 时调用；Off 路径零额外开销。</para>
    /// </summary>
    private static List<SlotOccupancyEntry> BuildAdapterOccupancyEntries(
        int resourceId,
        Dictionary<int, List<TimeWindow>> resourceOccupancy,
        ConstraintContext constraints)
    {
        var entries = new List<SlotOccupancyEntry>();
        if (!resourceOccupancy.TryGetValue(resourceId, out var windows) || windows.Count == 0)
        {
            return entries;
        }

        entries.Capacity = windows.Count;
        foreach (var window in windows)
        {
            entries.Add(new SlotOccupancyEntry
            {
                Window = window,
                MaterialId = constraints.ProductTimeline.TryGetMaterialAtEnd(resourceId, window.End, out var materialId)
                    ? materialId
                    : null
            });
        }

        return entries;
    }

    /// <summary>
    /// 取「按 Start 升序」的日历表（每次调用都等价于原 <c>calendar.OrderBy(w =&gt; w.Start)</c>，但只在必要时真排）。
    /// </summary>
    /// <remarks>
    /// 语义等价性：<c>OrderBy</c> 是**稳定排序** —— 源表若已非递减，排序结果与源表**逐元素相同**（含等值元素的相对次序）
    /// ⇒ 已有序时直接返回源表与改前行为**完全一致**；只有在自检到逆序时才走原 <c>OrderBy(...).ToList()</c>。
    /// 自检 O(C)、每张表只做一次（结果按「资源 Id + 源列表引用 + 元素数」缓存），故 700k 次调用的稳态成本是 O(1)。
    /// 缓存由 <see cref="Schedule"/> 入口清空 ⇒ 不会跨 Run 复用旧日历。
    /// </remarks>
    private List<TimeWindow> GetAscendingCalendar(int resourceId, List<TimeWindow> calendar)
    {
        if (_calendarAscendingCache.TryGetValue(resourceId, out var cached)
            && ReferenceEquals(cached.Source, calendar)
            && cached.Source.Count == calendar.Count)
        {
            return cached.Ascending;
        }

        var ascending = true;
        for (var i = 1; i < calendar.Count; i++)
        {
            if (calendar[i].Start < calendar[i - 1].Start)
            {
                ascending = false;
                break;
            }
        }

        var resolved = ascending ? calendar : calendar.OrderBy(w => w.Start).ToList();
        _calendarAscendingCache[resourceId] = (calendar, resolved);
        return resolved;
    }

    /// <summary>
    /// 在窗口内找第一个空闲槽（按资源占用窗线性扫描）。
    ///
    /// 性能口径（原「TODO P15：性能优化（§十九）」已闭合 —— 2026-09-24 改写，勿再按原技术清单重写本方法）：
    ///   端到端目标「10万 Task / 15 分钟」**经实测达成**，故原 TODO 所列五条（Interval Timeline /
    ///   资源时间轴内存索引 / 避免 O(N²) 全 Task 扫描 / Setup 只局部更新 / Candidate 只传播实际变化）
    ///   不再是待办项。
    ///   实测（2026-09-20 性能标定；FORWARD/FULL；200 资源 × 500 Task/资源 = 10万 Task；物料池 500；
    ///   EXACT 规则 5% + DEFAULT 30%；单窗口 90 天日历；seeded 可重放）：
    ///     P2 默认预算(500/50) = 173s；P3 上限(5000/150) = 220s；红线 900s → 余量 ≥ 75%；
    ///     全部 Success 且 0 未排。
    ///   报告：《APS_V1_Setup换型_性能标定报告与预算参数修订提值_1号位致3号位_v1.0_20260920.md》。
    ///   已落地的性能加固：Phase5 CompactGaps / OptimizeSegment 的段内 O(n²) 全表扫描改为 TaskIndex
    ///   三重索引（BySource / ByResource / ContinuationByPi + FreeByPi，FinalDraftId→PI 反查 O(1)）。
    ///   复核触发条件：真实日历接入 / 规模 &gt; 15万 Task / 规则密度 &gt; 30% / 性能红线调整。
    /// </summary>
    /// <summary>无已占窗时共用（只读，绝不写入）。2026-11-26（P0-3）。</summary>
    private static readonly List<TimeWindow> EmptyOccupancy = new();

    private TimeWindow? FindFirstAvailableSlot(
        DateTime windowStart,
        TimeSpan duration,
        int resourceId,
        Dictionary<int, List<TimeWindow>> resourceOccupancy)
    {
        // ── 性能（2026-10-08，2号位 全量测试暴露）：**每次调用**都 `OrderBy(...).ToList()` 是 O(W log W)
        //   且**每次都分配一个 W 元素的新数组**（W = 该资源累计占用窗数）。全量场景下 W ≈ 需求条数
        //   ⇒ 本方法被调用 O(N) 次 ⇒ 合计 O(N² log W) + O(N²) 分配，是「单条成本随 N 上升」的主要来源之一。
        //   占用窗在**正排**下天然按 Start 递增追加（每条新任务落在既有占用之后）⇒ 绝大多数调用时表**已有序**，
        //   此时 `OrderBy` 的结果与**原表逐元素相同**（OrderBy 是稳定排序，非递减序列排序后不变）⇒ 可直接用原表，
        //   零分配、零排序。**只有真的乱序时**才回落到原 `OrderBy(...).ToList()`（行为与改前逐字一致）。
        //   本优化**不假设**任何写入方维持有序 —— 每次调用都自检，故对任意输入都保持原语义（零回归）。
        // 性能计数（§九「SlotSearch 次数」）：正排找槽（本方法是 §7.3 点名的重复排序点）。
        // 2026-10-20 十九刀：本方法 16k 档被调 4,026 万次 ⇒ 三次 `AsyncLocal.Value` 取值本身就要秒级。
        //   改走缓存重载（`_diag` 在 `Schedule()` 入口取一次），计数口径逐字不变。
        SolverDiagnostics.CountSlotSearch(_diag);
        long swSlot = SolverDiagnostics.HotspotStart(_diag);

        // ── 2026-10-08 SlotSearch 索引化：**二分跳段**（取代「每次 O(W) 自检有序 + 从头找缝」）──
        //   不变式（见 AddOccupancyWindow）：该列表按 `Start` 升序，且窗互不重叠（⇒ `End` 随 `Start` 非降）。
        //   跳段依据：`End <= windowStart` 的窗对结果**无贡献** ——
        //     · 不可能触发早退：`Start <= End <= windowStart < windowStart + duration`（`duration` 为正）；
        //     · 不推进 `cursor`（`cursor = max(cursor, End)` 仍为 `windowStart`）。
        //   故可整体跳过「`Start <= windowStart`」这段前缀；其中**跨窗**（`End > windowStart`）至多一个，
        //   用一次回退纳入（窗互不重叠时恰好退 0~1 步）。
        // ── 2026-11-26（0号位 v1.7 §4 P0-3）：**不让一个未初始化的资源打挂整轮** ──
        //   占用表按 `Resources` 预置；若某资源**没有任何已占窗**（首次使用、或只在资格集里出现），
        //   原写法 `resourceOccupancy[resourceId]` 直接下标 ⇒ `KeyNotFoundException` ⇒ 整轮求解中断。
        //   ⇒ 未命中取**空占用**（语义 = 该资源尚无已占窗），**不**因此把它当成「可用」：
        //     「能否排下」仍由 `FindForwardSlot` 的**日历闸**决定（缺日历/缺资格在那里就返回 null）。
        //   ⚠ 0号位 逐字：「缺资源定义/资格/日历不能默认可用；局部诊断/合法未排，
        //     不让一个坏资源无证打挂整轮」。
        if (!resourceOccupancy.TryGetValue(resourceId, out var occupied))
        {
            // 2026-11-26（0号位 v1.8 §1）：**严格模式下这里已不可达** —— `FindForwardSlot`
            //   已按 `DefinedResourceIds` 把「资源未知」与「占用未装载」挡在外面，
            //   能走到这里的只剩「载荷未下发 `Resources`」的 fail-open 分支（旧载荷/单元夹具）。
            //   该分支下「资源是否存在」本身没有事实可判 ⇒ 退回旧行为（空占用），由日历闸兜底。
            occupied = EmptyOccupancy;
        }

        // ── 2026-10-26 第十一刀：试过「二分跳窗」取代「逐个窗往后挪」，**实测为反向优化，已回滚** ──
        //   想法：旧写法每跨一个冲突窗才前进一格，改为「二分找段尾、cursor 直跳段尾」。
        //   实测（PV190，同一段卡顿 `p2_done=1696`，采样器 CSV 逐 5 s）：
        //     旧写法 726 s / 3.697e8 次 = **1.96 µs 每次**；
        //     二分跳窗 ≥316 s / 1.143e8 次 = **2.76 µs 每次（+41%）**，卡顿预期反而拉长到约 1,030 s。
        //   为何更慢：`occupied` 是大表（十万量级 TimeWindow），旧写法的线性前扫是**顺序访问**（预取命中）；
        //     二分每次探测都跳到随机位置 ⇒ 每轮十几次 cache miss，而跳窗在「连续占满」形状下轮数 ≈ 段长/duration，
        //     于是每轮都付一次随机寻址。且不建索引时「跳过一段连续窗」本身不可能少读内存 ⇒ 不变量全在也快不了。
        //   ⚠ 结论：**这条路的常数已经压不动了**。但 2026-10-27 直测把当时那句
        //     「找槽次数才是主因」**证伪**了 —— `SlotSearch` 实测 0.14~0.2 µs/次，全程 2,050 万次
        //     只花 4.9 s（PV190 10 分钟档），连 1% 都不到；那个 1.96 µs 是「冻死时长 ÷ 期间调用增长」
        //     算出来的，把同期别的工作也算进了单次成本，**错约 20 倍**。
        //     ⇒ 「削找槽次数」这条方向**作废**，不要再往这儿投工。
        //   2026-10-26 回滚后据用户指示删除 `OccupancyGapLocator.cs` 及其测试（零调用方的死代码）；
        //     本段注释与上面的实测数字保留 —— 它是「不要重走这条路」的唯一证据。
        int lo0 = 0, hi0 = occupied.Count;
        while (lo0 < hi0)
        {
            var mid = (lo0 + hi0) / 2;
            if (occupied[mid].Start <= windowStart) lo0 = mid + 1; else hi0 = mid;
        }
        int startIdx = lo0;

        // ── 2026-11-16（PV 999507 根因·Phase2 同源）：回退**跳过零时长窗** ──
        //   原条件只看 `End > windowStart`，默认「窗互不重叠 ⇒ End 随 Start 非降」。
        //   零时长窗 `[X, X]` 与真实窗 `[X, X+45m]` 同起点时 End 单调被打破 ⇒ 回退停在零时长窗上
        //   ⇒ 真实窗被跳过 ⇒ 后面的 Task 被排进真实窗内部（Phase4 侧实测 14:52:36→14:59:46）。
        //   Phase4 侧已禁止登记零时长窗；这里同步加固，避免 Phase2 自身在同类形状上复发。
        while (startIdx > 0
               && (occupied[startIdx - 1].End > windowStart
                   || occupied[startIdx - 1].End <= occupied[startIdx - 1].Start))
        {
            startIdx--;
        }

        var cursor = windowStart;

        for (int i = startIdx; i < occupied.Count; i++)
        {
            var occ = occupied[i];
            if (occ.Start >= cursor + duration)
            {
                // 找到间隙
                SolverDiagnostics.HotspotEnd(_diag, swSlot, SolverDiagnostics.Hotspot.SlotSearch);
                return new TimeWindow(cursor, cursor + duration);
            }
            cursor = occ.End > cursor ? occ.End : cursor;
        }

        // 最后一个占用槽之后的空间
        SolverDiagnostics.HotspotEnd(_diag, swSlot, SolverDiagnostics.Hotspot.SlotSearch);
        return new TimeWindow(cursor, cursor + duration);
    }

    /// <summary>
    /// 检查候选窗口是否在日历内
    /// </summary>
    private bool IsWithinCalendar(
        TimeWindow candidate,
        int resourceId,
        ConstraintContext constraints)
    {
        if (!constraints.ResourceCalendars.TryGetValue(resourceId, out var calendar))
        {
            return false;
        }

        return calendar.Any(c => c.Start <= candidate.Start && c.End >= candidate.End);
    }

    /// <summary>
    /// 检查是否与已占用时间冲突
    /// </summary>
    private bool HasConflict(
        TimeWindow candidate,
        int resourceId,
        Dictionary<int, List<TimeWindow>> resourceOccupancy)
    {
        long swHc = SolverDiagnostics.HotspotStart();

        // ── 2026-10-08 SlotSearch 索引化：二分定区间 + 区内检查（取代全表 `Any`）──
        //   不变式同上（按 `Start` 升序、互不重叠）。与 `candidate` 重叠的窗必须 `Start < candidate.End`
        //   （否则 `Start >= End_c` ⇒ 不重叠）⇒ 只需检查该前缀；其中 `End <= candidate.Start` 者不重叠，
        //   且因 `End` 随 `Start` 非降 ⇒ 该段是**连续前缀**，二分 + 回退即可界定，通常只查 0~1 个窗。
        // 同上（2026-11-26 P0-3）：无已占窗 = 无重叠。
        var occupied = resourceOccupancy.TryGetValue(resourceId, out var occ2) ? occ2 : EmptyOccupancy;
        int hi = occupied.Count, lo = 0;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (occupied[mid].Start < candidate.End) lo = mid + 1; else hi = mid;
        }
        int upper = lo;                       // 前 upper 个窗满足 Start < candidate.End
        int lower = upper;
        while (lower > 0 && occupied[lower - 1].End > candidate.Start) lower--;
        for (int i = lower; i < upper; i++)
        {
            if (Overlaps(candidate, occupied[i]))
            {
                SolverDiagnostics.HotspotEnd(swHc, SolverDiagnostics.Hotspot.HasConflict);
                return true;
            }
        }

        SolverDiagnostics.HotspotEnd(swHc, SolverDiagnostics.Hotspot.HasConflict);
        return false;
    }

    /// <summary>
    /// 检查两个时间窗是否重叠
    /// </summary>
    private bool Overlaps(TimeWindow a, TimeWindow b)
    {
        return a.Start < b.End && a.End > b.Start;
    }

    /// <summary>
    /// 创建 FinalTaskDraft
    /// 文档：§四 4.2、§五 5.1、§十六 Firm/Frozen/Execution 继承
    /// Task.Quantity = NetOutputQty（净合格产出）
    /// Task.PlannedProcessQty = 计划加工量（用于资源能力占用计算）
    /// TaskType 继承 Demand 的 Firm/Frozen/Execution 标记
    /// </summary>
    /// <summary>
    /// OperationPlanningMode 非资源工序判定（UNCONSTRAINED / WAIT_ONLY）：
    /// 不占资源、保留工艺时间走链（0号位 20260922 无设备小工序裁决）。
    /// </summary>
    /// <summary>
    /// B.2：TraceLevel 值域归一。
    /// 上游 <see cref="SetupOptimizer.SetupResolution.TraceLevel"/> 按 0号位 §5.1/§5.3 填「全大写」字面量（"INFO"/"WARNING"），
    /// 而 2号位 r13494 的 <see cref="SolveTraceNote.Level"/> 契约值域为「首字母大写」（Info/Warning/Error）。
    /// 不归一即会写出两套值 → 4号位 数据质量查询/2号位 落库按值过滤时漏数。此处为唯一转换点。
    /// 未知值一律回落契约默认 "Info"（Level 为不可空 string，禁止写 null）。
    /// </summary>
    private static string NormalizeTraceLevel(string? level)
        => level switch
        {
            null => "Info",
            "INFO" => "Info",
            "WARNING" => "Warning",
            "ERROR" => "Error",
            _ => level   // 已是契约值域（Info/Warning/Error）或其他自定义值 → 原样透传，不吞信息
        };

    private static bool IsNonResourceMode(string? mode)
        => string.Equals(mode, "UNCONSTRAINED", StringComparison.Ordinal)
        || string.Equals(mode, "WAIT_ONLY", StringComparison.Ordinal);

    /// <summary>
    /// 非资源工序 Task（0号位 20260922 裁决：非资源工序也产出 Task，ResourceId=NULL，不占资源时间轴）。
    /// 时长分两类（0号位 2026-10-27 §1-R05-27-09，见方法内注释）：
    ///   · <c>WAIT_ONLY</c>      = 整批固定等待 ⇒ <c>StandardDuration × 1</c>（**不**乘件数）
    ///   · <c>UNCONSTRAINED</c>  = 每件标准工时 ⇒ <c>StandardDuration × PlannedProcessQty</c>
    /// 两类都**不除** CapacityFactor（非资源无产能系数）。
    /// backward=true 以 anchorTime 为结束倒推；false 以 anchorTime 为开始正推。
    /// </summary>
    private FinalTaskDraft CreateNonResourceTask(
        LogicalProductionDemand demand,
        OperationNode operation,
        DateTime anchorTime,
        bool backward,
        string? batchDraftKey = null)   // P0-01/P0-02：本批归批键（null ⇒ 回落 ExecutionBatchKey(demandKey, 1)）
    {
        // ── 2026-10-28｜R05-27-09：WAIT_ONLY 不再被数量倍乘 ──
        //   0号位 2026-10-27《01_正式回复1号位_R04秒转分钟唯一装配_WAIT_ONLY_AUTO与R06本地先修…》§1-R05-27-09：
        //   「`CreateNonResourceTask` 现将 `WAIT_ONLY` 与 `UNCONSTRAINED` 统一乘 `PlannedProcessQty`，
        //     请你先按已有 `WAIT_ONLY` 为**等待约束、不占 Resource** 的冻结语义核代码路径，
        //     区分「整批等待仅计一次」和「每件标准工时按件」的处理，不能把另一类型一起改错。
        //     最小验证 Qty=1 与 100：如果等待事实为固定 30 分钟，排程不应变成 3000 分钟；
        //     加工型工时则保留数量倍率。」
        //   分叉点（只拆 WAIT_ONLY，另一类逐字不变）：
        //     · `WAIT_ONLY`       = 整批固定等待 ⇒ 时长 = `StandardDuration`（**×1**，与件数无关）
        //     · `UNCONSTRAINED`   = 非资源，但仍是**每件标准工时** ⇒ 保留 `× PlannedProcessQty`
        //   两者此前被同一行吃掉，才让「固定 30 分钟等待」在 Qty=100 时膨胀成 3000 分钟。
        var isWaitOnly = string.Equals(operation.OperationPlanningMode, "WAIT_ONLY", StringComparison.Ordinal);
        var durationMinutes = isWaitOnly
            ? operation.StandardDuration
            : operation.StandardDuration * demand.PlannedProcessQty;
        var duration = TimeSpan.FromMinutes((double)durationMinutes);
        var start = backward ? anchorTime - duration : anchorTime;
        var end = backward ? anchorTime : anchorTime + duration;

        // AUD-1-002：执行批身份（跨 Stage 工序链）与 **Stage 执行批身份**（Stage 内 MES 批）分开 —— 见 StageExecutionBatchKey 注释。
        var executionBatchDraftKey = batchDraftKey ?? ExecutionBatchKey(demand.LogicalDemandKey);
        var producesStageBatchKey = ProducesStageExecutionBatchKey(demand);

        return new FinalTaskDraft
        {
            FinalDraftId = Guid.NewGuid().ToString(),
            SourceDraftId = demand.LogicalDemandKey,
            MaterialId = demand.MaterialId,
            FactoryId = demand.FactoryId,
            StageCode = operation.StageCode ?? string.Empty,
            OperationCode = operation.OperationCode,
            TaskType = "PRODUCTION",
            ResourceId = null,             // 非资源工序：不占资源（0号位 20260922）
            ResourceCode = string.Empty,
            RouteCode = operation.RouteCode,
            PathId = operation.PathId,
            Quantity = demand.NetOutputQty,
            PlannedProcessQty = demand.PlannedProcessQty,
            UOM = demand.UOM ?? string.Empty,
            PlannedStartTime = start,
            PlannedEndTime = end,
            // Duration-1：非资源工序与 FINITE 同源但**不除** CapacityFactor（非资源无产能系数，见本方法 XML 摘要口径）
            EffectiveProcessMinutes = durationMinutes,
            SetupTime = 0m,                // 非资源无换型
            SetupSource = null,            // 非资源无 Setup 来源
            Priority = demand.DemandSequence,
            IsVirtual = false,
            // 非资源工序 Task 同样属该执行批 ⇒ 与资源 Task 共 Key（v1.6：FinalTask 一律回传）。
            // P0-02：键域为 (需求键, 批序号)；批键由本批入参给定，缺省即 1 号批。
            ContinuationKey = demand.ContinuationKey,
            ExecutionBatchDraftKey = executionBatchDraftKey,
            // AUD-1-002：Stage 内 MES 执行批身份（C 桶给值、A/B 留空）；**不是**上面那个跨 Stage 链键。
            StageExecutionBatchDraftKey = producesStageBatchKey
                ? StageExecutionBatchKey(executionBatchDraftKey, operation.StageCode)
                : null,
            StageExecutionBatchQty = producesStageBatchKey ? demand.NetOutputQty : null
        };
    }

    /// <summary>
    /// 生成执行批键（P0-02，0号位 2026-10-07《未命名的Markdown文件 (5).md》）。
    ///
    /// 【为什么改键域】旧键 <c>EB|{demand}|{route}|{path}</c> 由 **Route/Path 派生** ⇒
    ///   ① 批身份被路由选择**反向决定**（0号位 判词：「把 LogicalDemand 当成了 Execution Batch」）；
    ///   ② 同一 Demand 拆出的 N 个批**会撞成同一个键**（同 Route / 同 Path）⇒
    ///      「同 Batch 共键、不同 Batch 必不同键」**结构性失效**。
    /// 新键只由 **(逻辑需求键, 批序号)** 决定 ⇒ 批身份是**主键**，Route/Path 是批的**属性**
    ///   （每批各自选一条完整 Path，见 P0-03），构造上保证「不同 Batch 即使同 Route/Path 也必不同键」。
    ///
    /// ⚠ 批序号由 `FormExecutionBatches` 产出（1 起、连续、确定性），**不由候选 Path 条数反推**
    ///   （0号位 裁决 §四）。
    /// </summary>
    public static string ExecutionBatchKey(string logicalDemandKey, int batchOrdinal = 1)
        => $"EB|{logicalDemandKey}|{batchOrdinal:D3}";

    /// <summary>
    /// **Stage 执行批归组键**（T-002 / T-005；AUD-1-002，0号位 2026-10-10《APS_V1_2_20261010.md》§3）。
    ///
    /// 【为什么必须与 <see cref="ExecutionBatchKey"/> 分开】
    ///   · `ExecutionBatchDraftKey` = **一条完整 Routing Path 的跨 Stage 工序链**身份
    ///     （一个执行批只允许一条完整 Path ⇒ 链上 N 条 Operation FinalTask 共享同一键）—— 1号位 的排程身份；
    ///   · `StageExecutionBatchDraftKey` = **Stage 内** MES 执行批身份（T-002：「TaskNo 是 **Stage 内** MES
    ///     执行批的 APS 跨版本业务身份」），2号位 据此归组 `TaskNo` / MES 工单；
    ///   · **T-003：一个 TaskNo 绑定一个 `MESWorkOrderNo`，MES 工单不跨 Stage。**
    ///
    /// 旧实现**从未给该字段赋值**（恒 null）⇒ 跨 Stage 的三道工序共用一个 `ExecutionBatchDraftKey`，
    ///   报告据此宣称「三工序共批交 2号位生成**一个** MES 工单」—— **与 T-003 直接冲突**。
    ///
    /// 【取值】`SEB|{ExecutionBatchDraftKey}|{StageCode}`：随执行批身份（不同批必不同键）且按 Stage 分域。
    ///   ⇒ 同 Stage 的 N 条 Operation Task 共享一个 Stage 键（**正例**）；跨 Stage 必得**不同**键（**反例**）。
    /// </summary>
    public static string StageExecutionBatchKey(string executionBatchDraftKey, string? stageCode)
        => $"SEB|{executionBatchDraftKey}|{stageCode ?? string.Empty}";

    /// <summary>
    /// AUD-1-002：本需求是否**产出 Stage 执行批键**。
    ///   · C 桶（非 A/B）⇒ **是** —— B-003：C 桶由 1号位 在 **Stage Execution Batch 层级**作 Batch Decision；
    ///   · A/B（`IsContinuation` / `NoSplitMerge`）⇒ **否** —— 既存 MES 执行批不参与普通拆合批，
    ///     与 3号位 落库口径逐字一致：「C 桶由 1号位 给 Stage 执行批键（**A/B 桶留空**）」
    ///     （`PeggingOrchestrator.cs:666`）。
    /// 桶判据与 `TryMergeOrSchedule` / `DecideExecutionBatchPlan` 的 A/B 闸**同源**（只认 `IsContinuation` / `NoSplitMerge`）。
    /// </summary>
    private static bool ProducesStageExecutionBatchKey(LogicalProductionDemand demand)
        => !demand.IsContinuation && !demand.NoSplitMerge;

    // ─────────────────────────────────────────────────────────────────────────
    // P0-03（0号位 2026-10-07《未命名的Markdown文件 (7).md》§六）：原
    //   `ResolveExecutionBatchKeyForRebuild(LogicalDemandKey, constraints)` **已删除**。
    //
    // 删除理由：它在 `keys.Count > 1` 时取**首批键**，本质是「**通过 LogicalDemandKey 猜批身份**」，
    //   正是 0号位 明文禁止的形态（「不允许再通过LogicalDemandKey猜批身份」）。
    //   它的存在会掩盖多批场景下的错归（Batch-002 的修复结果被写回 Batch-001 的键）。
    //
    // 替代：Phase4 局部修复改为**逐批**展开
    //   （`PhaseFourLocalRepair.ExpandRepairUnits`：本批键 + 本批数量 + 本批已选路径），
    //   由调用方把**本批真实批键**逐批传入 `CreateTask` / `CreateSplitTask`，
    //   求解层不再存在任何「从需求键反推批键」的路径。
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// 一个执行批（Execution Batch）的排程草稿（P0-01 / P0-02，0号位 2026-10-07 (5).md）。
    ///
    /// 冻结单位：**执行批是 Routing 择优的业务单位**（「每个 Execution Batch 只允许一条完整 Path」）。
    /// 因此 `BatchDraftKey` 只依赖 (逻辑需求键, 批序号)，与 Route/Path **无关**。
    /// </summary>
    public sealed record ExecutionBatchDraft(
        string BatchDraftKey,            // EB|{逻辑需求键}|{批序号:D3}
        string SourceLogicalDemandKey,
        int Ordinal,                     // 1 起、连续
        decimal NetOutputQty,            // 本批**执行**净产出（第二类向上圆整后的整数）
        decimal PlannedProcessQty,       // 本批计划加工量（各批求和 = 需求 PlannedProcessQty）
        // ── 0号位 v1.7（2026-11-19）两类小数：**原始净量**（永不改写，只读留痕）──
        //   第一类（整数需求被拆批）：取整发生在批形成，`Q_raw` 仍是整数 ⇒ 与 NetOutputQty 一致（不需额外承载）；
        //   第二类（原生小数）：`NetOutputQty` = 向上圆整后的**整数执行批净量**，`RawNetOutputQty` 保留原始小数，
        //     供 ① 合批时按「组原始合计一次 ceil」（N-03/N-04，禁逐需求圆整）② Phase5 需求份额仍按原始净量闭合。
        //   缺省 0 ⇒ 视同「无圆整」（回落 NetOutputQty），既有构造点逐字不变。
        decimal RawNetOutputQty = 0m)
    {
        /// <summary>本批**原始**净量（未圆整）；未登记时回落 <see cref="NetOutputQty"/>（A/B、第一类、无圆整）。</summary>
        public decimal EffectiveRawNet => RawNetOutputQty > 0m ? RawNetOutputQty : NetOutputQty;
    }

    /// <summary>
    /// 解析需求对应的 ⑧块 Batch Policy（**P0-01 整改**，0号位 2026-10-07《未命名的Markdown文件 (7).md》§四）。
    ///
    /// **键域 = Material + ProductionDepartment**（冻结 B-001；`TaskSplitRuleConfig` / `BatchPolicyRuleSnapshot` 同口径）。
    /// 解析顺序（**AUD-1-004 整改后只剩「精确命中」一条**）：
    ///   ① `(demand.MaterialId, deptId)` **精确命中** —— deptId 由 `(MaterialId, StartStageCode)` 从
    ///      `DomainSolveRequest.MaterialStageDepartmentContexts` 反查，**与既有「部门锁定」同口径，不另造部门、不跨部门选优**；
    ///   ② 未精确命中 ⇒ `null`（**缺策略**）。⚠ P0-01 后 `null` **不再**意味着「不拆、恒 1 批」：
    ///      C 桶需求一律判 `BATCH_POLICY_MISSING` 并 **Fail Closed**（见 `DecideExecutionBatchPlan`）。
    ///
    /// **禁止**回落到「全局默认批量策略」—— 0号位 (7).md §十一 第 3 条明文：1号位不得自行创造全局默认策略。
    /// **禁止**把 `ProductionDepartmentId == null` 的历史记录当 Material 级默认 —— 见 AUD-1-004 整改注释。
    /// </summary>
    /// <summary>
    /// **B-013 / 06 v1.36 §1（`:17`）/ §272 / §281：Batch Policy 逻辑状态（三态 ＋「状态不可获得」）**
    /// （1号位 **必须显式消费**）。
    ///   · <see cref="Valid"/>   —— 精确业务键命中**且**满足发布/有效化资格；
    ///   · <see cref="Missing"/> —— **经可靠核对证明**「本业务键确实无可用规则」
    ///     ⇒ 06 §281：「**完全缺配**的合法 C 桶…按本业务键 MISSING 处理」⇒ 走 B-010 `Q_C` 兜底；
    ///   · <see cref="Invalid"/> —— **有同键但不满足发布/有效化资格**（冲突/不合法/失效且未治理隔离）
    ///     ⇒ 06 §281 逐字：「**不得假装 MISSING 兜底，应暴露 Issue 等待治理**」；
    ///   · <see cref="Unknown"/> —— **状态不可获得**（0号位 2026-10-13《未命名的Markdown文件4.md》§3.3 逐字：
    ///     「`UNKNOWN / NOT_DELIVERED / LOAD_ERROR`……按现有运行错误/输入契约缺陷处理，**不能直接当 MISSING**；
    ///     **不得静默失去净需求**」）⇒ 与 <see cref="Invalid"/> **同款 Fail Closed**，但**原因类别不同**
    ///     （**输入契约缺陷**，不是业务治理 Issue）。
    ///
    /// ⚠ **0号位 2026-10-13 §3.2 逐字（**推翻我方原「今日行为合规」论证**）**：「你方写道『现行载荷 `INVALID`
    ///   不可达，因此今日空集合/无命中可以按 `MISSING` 兜底』。**该推论不能接受**。接口把无效规则提前过滤，
    ///   恰恰说明从空集合**无法区分『真正无规则』和『存在无效规则但未传入』**……它**不授权在信息不完整时把
    ///   未知状态自动升级为确定的 `MISSING`**。」
    ///   ⇒ 现行载荷（**无状态位**、投影**只取有效规则**）下，1号位 **对任一非命中键都无法证明「完全缺配」**
    ///     ⇒ 一律判 <see cref="Unknown"/>，**不得**判 <see cref="Missing"/>。
    ///   <see cref="Missing"/> 分支**保留**（载体到位后由 2号位 可信状态激活）—— **今日不可达**。
    ///
    /// ⚠ 06 §17 逐字：1号位「**不能仅凭旧 `BatchPolicies` 规则行集合为空或查不到行就无差别返回 NULL**」
    ///   —— 本枚举即为此而设（旧形态 `return null` 已判违规）。
    /// </summary>
    internal enum BatchPolicyMatchState
    {
        Valid,
        Missing,
        Invalid,
        Unknown
    }

    /// <summary>三态解析结果：状态 + 命中策略（非 <see cref="BatchPolicyMatchState.Valid"/> 时恒 `null`）+ 可追溯匹配来源。</summary>
    internal readonly record struct BatchPolicyResolution(
        BatchPolicyMatchState State,
        BatchPolicyRuleSnapshot? Policy,
        string MatchSource);

    /// <summary>
    /// 解析需求对应的 ⑧块 Batch Policy，并**显式给出逻辑状态**（B-013；旧 `return null` 单值形态已废弃）。
    ///
    /// ⚠ **2026-10-13 行为纠正（0号位《未命名的Markdown文件4.md》§3.2／§3.3）——「不可证」不得升级为 `MISSING`**：
    ///   投影端 `LPS.APS.Core/Dto/FrozenStrategySnapshot.cs:294` 自述本块「仅业务键 + 参数，**不含审计字段**
    ///   （Id/Created/Updated/**IsActive** —— 投影时**只取有效规则**）」⇒ 无效行**在上游已被滤掉**。
    ///   0号位 逐字：从空集合**无法区分**「真正无规则」与「存在无效规则但未传入」⇒
    ///   **「完全缺配 ⇒ MISSING」的前提是「已经可靠证明完全缺配」**，而现行载荷**给不出这个证明**。
    ///   ⇒ **凡本函数不能证明「确无规则」的情形（⑧块整体为空／本键无命中／业务键不完整）一律判 `Unknown`**，
    ///     **不判 `Missing`** ⇒ 调用方按**输入契约缺陷 Fail Closed**，**不启 `Q_C`**（`Q_C` 只留给可信 `Missing`）。
    ///
    /// ⚠ **`Missing` 与 `Invalid` 当前均不可达（如实登记，非宣称已达标）**：`Invalid` 因投影只取有效规则而
    ///   结构上到不了 1号位；`Missing` 因**载荷无状态位、无法证明「确无规则」**而不可判。⇒ 已按 06 §17
    ///   「仅允许经 1/2号位 契约审核确认**最小 DTO 或逻辑状态载体**」提交最小技术合同修正（另件《Batch Policy
    ///   三态载体最小技术合同修正_1号位致2号位_v1.0_20261013.md》）；**不自行新增字段**（06 §17「此处不预命名新字段」）。
    ///   两个分支的判据与消费口径**已落码**，待 2号位 可信状态到位即激活。
    /// </summary>
    internal static BatchPolicyResolution ResolveExecutionBatchPolicy(
        LogicalProductionDemand demand,
        DomainSolveRequest request,
        ConstraintContext constraints)
    {
        // 2026-11-20（本号位）：**判定核心**抽成 DTO 版（`ResolveExecutionBatchPolicyCore`），供
        //   D-04「10,225 条 Batch Policy 分类」诊断**离线复算**使用 —— 诊断出口在测试侧，不能再建第二套判定。
        //   本方法 = 原实现逐字委托，行为**逐位不变**。
        return ResolveExecutionBatchPolicyCore(
            demand.MaterialId,
            demand.StartStageCode,
            request.MaterialStageDepartmentContexts,
            request.StrategySnapshot,
            constraints.ExecutionBatchPolicies);
    }

    /// <summary>
    /// ⑧块 Batch Policy 判定的 **DTO 版核心**（2026-11-20 抽出，行为与 <see cref="ResolveExecutionBatchPolicy"/> 逐位一致）。
    /// 用途：①生产路径（上面委托）；②D-04 离线诊断（测试侧直接按 request DTO 复算，**不复制判定公式**）。
    /// </summary>
    internal static BatchPolicyResolution ResolveExecutionBatchPolicyCore(
        int materialId,
        string? startStageCode,
        IReadOnlyList<MaterialStageDepartmentContextDto> stageDeptContexts,
        SolverStrategySnapshot? snapshot,
        IReadOnlyList<BatchPolicyRuleSnapshot> policies)
    {
        // 部门反查（两条路径共用）：与 2号位 `BuildStates` 推导键集**同源**
        //   （同查 `MaterialStageDepartmentContexts`）⇒ 按本载体查键**必命中**（贵件 v1.1 §2.4「键集」）。
        int? deptId = null;
        if (!string.IsNullOrEmpty(startStageCode))
        {
            foreach (var ctx in stageDeptContexts)
            {
                if (ctx.MaterialId == materialId
                    && string.Equals(ctx.StageCode, startStageCode, StringComparison.Ordinal))
                {
                    deptId = ctx.ProductionDepartmentId;
                    break;
                }
            }
        }

        // ══ 2026-10-13：2号位 已落「三态＋不可用」最小载体 `SolverStrategySnapshot.BatchPolicyStates` ══
        //   （《APS_V1_20261013_BatchPolicy三态载体最小形态已落码_2号位致1号位_v1.1_20261013》§二）
        //   非 `null` ⇒ **以载体为唯一判定源**，映射按贵件 §2.5：`Valid→Valid`／`Missing→Missing`／
        //     `Invalid→Invalid`／**`Unavailable→Unknown`**。
        //   `null` ⇒ **接口未传递状态**（旧载荷／未适配生产者）⇒ 走下方**现行口径**（贵件 §三「切换时请保留
        //     `null` 分支」；生产路径 `PeggingOrchestrator` 恒非 null，故该分支只对测试夹具生效）。
        //   ⚠ **键未命中 ⇒ 载体缺陷 ⇒ Fail Closed（判 `Unknown`），绝不推断 `Missing`** —— 我方 C-2 条件；
        //     贵件 §2.4 亦逐字「键未被覆盖 ⇒ 按『状态不可获得』处置（**不得推断**）」。
        if (snapshot?.BatchPolicyStates is { } states)
        {
            return ResolveFromCarrier(materialId, deptId, states, policies);
        }

        if (policies.Count == 0)
        {
            // ⚠ 2026-10-13 纠正：**不得**再按 06 §281 判 `Missing`（那需要「已可靠证明完全缺配」，本载荷给不出）。
            //   0号位 逐字：「接口把无效规则提前过滤，恰恰说明从空集合**无法区分**『真正无规则』和『存在无效规则
            //   但未传入』」⇒ 归 `Unknown`（状态不可获得）⇒ 调用方 Fail Closed，**不启 `Q_C`**。
            //   本分支**只对 `BatchPolicyStates is null` 的旧载荷／测试夹具生效**。
            return new BatchPolicyResolution(
                BatchPolicyMatchState.Unknown, null,
                "⑧块整体为空 ⇒ 无法区分「确无规则」与「有规则但全被上游过滤」（载荷无状态位）");
        }

        if (deptId is int d)
        {
            foreach (var p in policies)
            {
                if (p.MaterialId == materialId && p.ProductionDepartmentId == d)
                {
                    return new BatchPolicyResolution(
                        BatchPolicyMatchState.Valid, p, $"精确命中 (Material={materialId}, Dept={d})");
                }
            }
        }

        // ── AUD-1-004（0号位 2026-10-10《APS_V1_2_20261010.md》§3，P0/CONFIRMED）修复 ──
        //   原「② `(MaterialId, ProductionDepartmentId == null)` 的 Material 级默认」兜底**已删除**。
        //
        //   理由（B-001 / B-006 / v5.1.10 收口④）：正式生效的 Batch Policy 只按
        //     `MaterialId + **明确** ProductionDepartmentId` **精确匹配**；`ProductionDepartmentId == null`
        //     的行是**历史兼容**记录，**不得**在 Solver 里重新变成「对所有部门生效」的默认策略 ——
        //     那等于 1号位 自造了一条业务上不存在的生效规则（§十一 第 3 条同向：不得自造默认策略）。
        //     投影端（2/3号位）已按 `HasValue` 排除 NULL 部门行；此处再兜底会把它们**复活**。
        //
        //   ⇒ 未精确命中**也不得**判 `Missing`（2026-10-13 纠正，见方法头注释）：「本键无命中」与「本键有规则
        //     但全被上游过滤」在现行载荷上**不可区分** ⇒ 判 `Unknown`（状态不可获得）⇒ 调用方 Fail Closed，
        //     **不启 `Q_C`**。**仍不静默套用历史默认**；历史 NULL 记录仍由 3号位 治理链追溯。
        return new BatchPolicyResolution(
            BatchPolicyMatchState.Unknown, null,
            deptId is null
                ? "业务键不完整（StartStageCode 无法反查 ProductionDepartmentId）⇒ 状态不可获得"
                : $"精确业务键无命中（Material={materialId}, Dept={deptId}；⑧块有行）");
    }

    /// <summary>
    /// **载体路径**（2026-10-13）：`SolverStrategySnapshot.BatchPolicyStates` 非 <c>null</c> 时的判定。
    ///
    /// 调用前提：<c>states is not null</c>（2号位 已按本 Run 业务键**逐键**给出「状态 ＋ 真实匹配来源」）。
    /// 语义（2号位 v1.1 件 §2.4／§2.5，**本方法只映射、不重判**）：
    /// <list type="bullet">
    ///   <item><c>Valid</c> ⇒ 精确命中且在**本 Run 生效时点**窗口内。**规则参数仍取 <c>BatchPolicies</c>**
    ///     （载体只给状态、不给参数）⇒ 本方法回查同键行取 <c>Min/Max/Preferred</c>。</item>
    ///   <item><c>Missing</c> ⇒ 经完整核对**确无**匹配规则 ⇒ 06 <c>:281</c> **允许** B-010 <c>Q_C</c> 软
    ///     Preferred 兜底（这是本载体的**目的**，不是回归）。</item>
    ///   <item><c>Invalid</c> ⇒ 本键有规则但不在生效窗口内／未治理隔离 ⇒ 06 <c>:281</c>「不得假装 MISSING
    ///     兜底，应暴露 Issue 等待治理」⇒ 调用方 Fail Closed。</item>
    ///   <item><c>Unavailable</c> ⇒ 技术失败（装载失败／未传递状态）⇒ 0号位 文件3 §2「不得直接视为 MISSING」
    ///     ⇒ 映射为我方 <see cref="BatchPolicyMatchState.Unknown"/>。</item>
    /// </list>
    ///
    /// **三处刻意 Fail Closed（均为「载体缺陷」而非业务状态，不静默降级）**：
    /// <list type="number">
    ///   <item><b>键未命中</b>（载体未覆盖本业务键）⇒ 判 <c>Unknown</c>，**绝不推断 <c>Missing</c>**
    ///     —— 2号位 §2.4 逐字「键未被覆盖 ⇒ 按『状态不可获得』处置（不得推断）」；我方 C-2 条件。</item>
    ///   <item><b>状态值越域</b>（枚举出现未来新增值）⇒ 判 <c>Unknown</c>，**不按 <c>Valid</c> 放行**（我方 C-3）。</item>
    ///   <item><b>状态 <c>Valid</c> 但取不到同键参数行</b> ⇒ 载体与载荷不一致 ⇒ 判 <c>Unknown</c>
    ///     （**不得静默降级为空参数成批**）。</item>
    /// </list>
    /// </summary>
    private static BatchPolicyResolution ResolveFromCarrier(
        int materialId,
        int? deptId,
        IReadOnlyList<BatchPolicyStateSnapshot> states,
        IReadOnlyList<BatchPolicyRuleSnapshot> policies)
    {
        BatchPolicyStateSnapshot? entry = null;
        foreach (var s in states)
        {
            if (s.MaterialId == materialId && s.ProductionDepartmentId == deptId)
            {
                entry = s;
                break;
            }
        }

        if (entry is null)
        {
            // C-2：键未被载体覆盖 ⇒ **载体缺陷** ⇒ Fail Closed，**不得推断 `Missing`**。
            return new BatchPolicyResolution(
                BatchPolicyMatchState.Unknown, null,
                $"载体缺陷：BatchPolicyStates 未覆盖本业务键 (Material={materialId}, "
                + $"Dept={(deptId?.ToString() ?? "null")}) ⇒ 按「状态不可获得」Fail Closed（不推断 Missing）");
        }

        switch (entry.State)
        {
            case BatchPolicyState.Valid:
                if (deptId is int d)
                {
                    foreach (var p in policies)
                    {
                        if (p.MaterialId == materialId && p.ProductionDepartmentId == d)
                        {
                            return new BatchPolicyResolution(
                                BatchPolicyMatchState.Valid, p, entry.MatchSource);
                        }
                    }
                }

                // 状态说 Valid、参数行却取不到 ⇒ 载体与载荷不一致 ⇒ Fail Closed（不静默降级为空参数成批）。
                return new BatchPolicyResolution(
                    BatchPolicyMatchState.Unknown, null,
                    $"载体与载荷不一致：State=Valid 但 BatchPolicies 无同键参数行 (Material={materialId}, "
                    + $"Dept={(deptId?.ToString() ?? "null")}) ⇒ Fail Closed");

            case BatchPolicyState.Missing:
                // 可信缺配 ⇒ 调用方走 B-010 `Q_C` 软 Preferred 兜底（06 :281）。
                return new BatchPolicyResolution(
                    BatchPolicyMatchState.Missing, null, entry.MatchSource);

            case BatchPolicyState.Invalid:
                // 可信无效 ⇒ 06 :281 不得冒充 MISSING 兜底（调用方 Fail Closed 并暴露 Issue）。
                return new BatchPolicyResolution(
                    BatchPolicyMatchState.Invalid, null, entry.MatchSource);

            case BatchPolicyState.Unavailable:
                // 技术失败 ⇒ 0号位 文件3 §2 不得直接视为 MISSING ⇒ 映射 `Unknown`。
                return new BatchPolicyResolution(
                    BatchPolicyMatchState.Unknown, null, entry.MatchSource);

            default:
                // C-3：枚举越域 ⇒ Fail Closed，**不按 Valid 放行**。
                return new BatchPolicyResolution(
                    BatchPolicyMatchState.Unknown, null,
                    $"载体状态值越域（{entry.State}）⇒ 按 Fail Closed 处置（不按 Valid 放行）");
        }
    }

    /// <summary>
    /// V1 合法批域判定（**P0-02 整改**，0号位 (7).md §五）。
    ///
    /// **合法批方案定义**：存在 `n ≥ 1` 与数量切分，使**每一批**数量 ∈ `[Min, Max]`，且各批之和 = `Qty`。
    ///   （`Min` 缺省 0；`Max` 缺省 ∞。）
    ///
    /// 判据（O(1)）：
    ///   · `!AllowSplit` ⇒ 唯一候选 = 单批 ⇒ 合法 ⇔ `Min ≤ Qty ≤ Max`；否则 **冲突**。
    ///     （v5.1.9 §7.3 `TaskSplitRuleConfig.AllowSplit` 逐字：「0且Qty&gt;Max时返回 `BATCH_POLICY_CONFLICT`」。）
    ///   · `AllowSplit` ⇒ 需 `∃n≥1: n·Min ≤ Qty ≤ n·Max`。
    ///       下界 `n ≥ ceil(Qty/Max)`（Max 给定时）；上界 `n ≤ floor(Qty/Min)`（Min&gt;0 时）。
    ///       基线批数取 `nMin = ceil(Qty/经济Max)`（每批 ≤ 经济 Max；批数最少 ⇒ Setup/在制最少）。
    ///
    /// **明令禁止的旧结论**（0号位 (7).md §五）：不得再写「Max 优先于 Min」或「Min 在 V1 无作用面」。
    ///   ⚠ **R-1（2026-10-12）口径已变**：经济 `Min/Max` 是**软优化输入**（03 §60 / 07 §4651），
    ///   `Qty=10/经济Min=6/经济Max=6` **不再**判 `BATCH_POLICY_CONFLICT`（旧结论作废）⇒ 产出**合法批**
    ///   （基线 n=2 ⇒ 5+5），**经济偏离由软层登记**（B-011）。**唯一**仍判冲突的是 `AllowSplit=false`
    ///   时……亦**不再**判冲突（07 §4651 逐字禁止把「Qty 大于经济 Max」当硬冲突）。
    ///
    /// A/B（`IsContinuation` / `NoSplitMerge`）⇒ 恒 1 批（既存执行批，不受普通 C 桶 Batch Decision 约束）。
    /// C 桶**缺有效 Batch Policy ⇒ `BATCH_POLICY_MISSING`**（P0-01，见下）。
    /// </summary>
    private static ExecutionBatchPlan DecideExecutionBatchPlan(
        LogicalProductionDemand demand,
        BatchPolicyRuleSnapshot? policy)
    {
        // A/B 已是**既存执行批**（v1.6 `:26` + B-003：A/B 不参加普通自由拆合批）⇒ 恒 1 批，
        //   不受本裁决的「缺策略 Fail Closed」约束（0号位 2026-10-08 §四末段明文）。
        if (demand.IsContinuation || demand.NoSplitMerge)
        {
            return ExecutionBatchPlan.Legal(1);
        }

        // ── P0-01（0号位 2026-10-08《未命名的Markdown文件 (1)(1).md》§四 / §九）──
        //   C 桶**缺有效 Batch Policy ⇒ Fail Closed**，判 `BATCH_POLICY_MISSING`。
        //
        //   禁止的旧形态：「缺策略 ⇒ 不拆，恒 1 批」—— 那等于 1号位 在内部自造了一套
        //     「默认策略 = 不拆批」的**隐藏业务规则**，会绕开正式硬业务配置产出未经约束的生产计划。
        //
        //   正式兜底链（0号位 20260928 四级）：① Material+ProductionDepartment 精确 → ② Material 默认
        //     → ③ **正式发布的 Global Batch Default** → ④ 仍无 ⇒ `BATCH_POLICY_MISSING`。
        //   ⚠ **第②级「Material 默认」已由 AUD-1-004（2026-10-10）在 Solver 侧删除**（NULL 部门行只作
        //     历史兼容，不得复活）⇒ 现态实际只剩 ① 与（上游投影后的）③。
        //   第③级由 2/3号位 在上游**投影成 Solver 可消费的有效 Policy** 后交给 1号位（§九：「不要求1号位
        //   自己维护 Global Default」）；**1号位 不得自行展开该级、更不得把末级 `null` 解释成「单批合法」**。
        if (policy is null)
        {
            return ExecutionBatchPlan.Missing(
                "BATCH_POLICY_MISSING：C 桶需求在 Solver 输入中找不到有效 Batch Policy"
                + "（仅 (Material + 明确 ProductionDepartment) 精确命中一条路径；"
                + "Material 级默认回落已于 AUD-1-004 删除）");
        }

        if (demand.NetOutputQty <= 0m)
        {
            return ExecutionBatchPlan.Legal(1);
        }

        decimal qty = demand.NetOutputQty;
        decimal min = policy.MinExecutionBatchQty ?? 0m;
        decimal? max = policy.MaxExecutionBatchQty;

        // ── R-1 边界：`经济 Min > 经济 Max` 是**策略自身矛盾**（≠「Qty 越出经济区间」）⇒ **仍判硬冲突** ──
        //   07 §4651 只禁止把「**Qty 大于经济 Max**」当硬冲突，**不**豁免「策略配置无效」。
        //   既有单测 ⑤（`Min=6 / Max=2` ⇒ `BATCH_POLICY_CONFLICT`、`IsMissingPolicy=false`）据此**保留**。
        if (max is decimal mv && mv > 0m && min > mv)
        {
            return ExecutionBatchPlan.Conflict(
                $"BATCH_POLICY_CONFLICT：批量策略配置无效（经济 Min={min} > 经济 Max={mv}）");
        }

        // ── R-1（2026-10-12，B-011 / 03 §60 / 07 §4651）──
        //   `AllowSplit=false` 是**独立的拆批业务资格**（03 §62「不因 Min/Max 软化而解除」）⇒ 恒 1 批；
        //   但 07 §4651 逐字：「**不得再将「Qty 大于经济 Max」本身作为硬冲突条件**」
        //   ⇒ **不再**因 `qty` 落在经济 `[Min, Max]` 之外判 `BATCH_POLICY_CONFLICT`。
        //   偏离量交由经济软层（`CompareBatchPlans`，R-2）如实比较，**不作为硬失败**。
        if (!policy.AllowSplit)
        {
            return ExecutionBatchPlan.Legal(1);
        }

        int nMin = max is decimal mx
            ? ClampToPositiveInt(Math.Ceiling(qty / mx))
            : 1;
        int nMax = min > 0m
            ? ClampToPositiveInt(Math.Floor(qty / min))
            : int.MaxValue;

        // ── R-1：经济区间**不整除**（`nMin > nMax`）**不再**判 `BATCH_POLICY_CONFLICT` ──
        //   03 §60 逐字：「不得把软经济区间用作 **C 桶硬失败**、物理容量或 PI/Stage 数量上限」；
        //   10 §77 逐字：「经济 Min/Max 偏离**不再触发**批量硬拆或 `BATCH_POLICY_CONFLICT`」。
        //   代表性回归 = 04 **BP-R1**（`Qty=10 / 经济Min=Max=6`）：旧实现 `nMin=2 > nMax=1`
        //     ⇒ 整条需求 Unscheduled；现行口径 ⇒ 取基线批数（`nMin`：每批 ≤ 经济 Max）产出
        //     **合法批**，经济偏离由软层登记（B-011「产生合法批次并记录软偏差」）。
        //   ⚠ 技术护栏（**非**业务上限、**非**物理单批上限）：防病态策略数据（如 `Max` 极小）令批数
        //     无界 ⇒ `BuildBatchFormation` 的批列表分配爆炸。正常数据永不触达。
        return ExecutionBatchPlan.Legal(
            Math.Min(Math.Max(nMin, 1), MaxTechnicallyFormableBatches));
    }

    /// <summary>
    /// R-1（2026-10-12）**技术护栏**（**非**业务上限、**非**物理单批上限、**非**冻结默认值）：
    ///   防**病态** Batch Policy 数据（如 `MaxExecutionBatchQty` 极小 ⇒ `ceil(Qty/Max)` 无界）令基线批数
    ///   无界 ⇒ `BuildBatchFormation` 的批列表分配爆炸。与 B-007「有界搜索技术预算」同性质：
    ///   只收不放、**仅对病态输入生效**，正常数据永不触达（⇒ 不改变任何真实业务结果）。
    /// </summary>
    private const int MaxTechnicallyFormableBatches = 100000;

    /// <summary>把可能溢出/非正的批数折算到 `[1, int.MaxValue]`（防 `decimal→int` 溢出）。</summary>
    private static int ClampToPositiveInt(decimal value)
    {
        if (value <= 1m) return 1;
        if (value >= int.MaxValue) return int.MaxValue;
        return (int)value;
    }

    /// <summary>
    /// 批数裁决结果：区分「合法批方案」/「策略冲突（无合法切分）」/「**缺有效 Batch Policy**」。
    ///
    /// P0-01（0号位 2026-10-08《未命名的Markdown文件 (1)(1).md》§四/§九）：缺策略是**独立的硬失败类**
    ///   （`BATCH_POLICY_MISSING`），既不得与 `BATCH_POLICY_CONFLICT` 混为一谈，
    ///   更不得回落成「合法单批」—— 那是 1号位 自造的隐藏业务默认。
    /// </summary>
    private readonly record struct ExecutionBatchPlan(bool IsLegal, int Count, string? ConflictReason, bool IsMissingPolicy)
    {
        public static ExecutionBatchPlan Legal(int count) => new(true, count, null, false);
        public static ExecutionBatchPlan Conflict(string reason) => new(false, 0, reason, false);
        public static ExecutionBatchPlan Missing(string reason) => new(false, 0, reason, true);
    }

    /// <summary>
    /// 执行批形成结果（P0-02）：`IsLegal=false` ⇒ 该需求**无合法批方案**，调用方须 fail-closed（不排该需求）。
    ///
    /// P0-01：`IsMissingPolicy=true` 表示失败类别是 **`BATCH_POLICY_MISSING`**（缺有效 Batch Policy），
    ///   否则为 **`BATCH_POLICY_CONFLICT`**（有策略但 Min/Max/AllowSplit 无合法切分）。
    ///   两者同属 **NonRepairable / HardFailure**（0号位 2026-10-08 §五）：Phase4 禁止进入普通 Local Repair。
    /// </summary>
    public sealed record ExecutionBatchFormation(
        bool IsLegal,
        string? ConflictReason,
        IReadOnlyList<ExecutionBatchDraft> Batches,
        bool IsMissingPolicy,
        bool IsPiContractPending = false)   // AUD-1-006：B-010 保守兜底的**前置事实**（PI 权威剩余量）未投影
    {
        public static ExecutionBatchFormation Legal(IReadOnlyList<ExecutionBatchDraft> batches)
            => new(true, null, batches, false);

        public static ExecutionBatchFormation Conflict(string reason)
            => new(false, reason, Array.Empty<ExecutionBatchDraft>(), false);

        /// <summary>
        /// **PI 契约缺口**（0号位 v1.5 请裁1 → A 方向）：策略 `Valid`、但 PI 权威事实未证。
        /// 出口码仍按 `BATCH_POLICY_CONFLICT` 走（**冻结 15 码不改**），但 `IsPiContractPending=true`
        /// 让上层**单列统计**，不计为真正的 Batch 策略冲突。
        /// </summary>
        public static ExecutionBatchFormation ConflictPiContractPending(string reason)
            => new(false, reason, Array.Empty<ExecutionBatchDraft>(), false, IsPiContractPending: true);

        /// <summary>P0-01：缺有效 Batch Policy（`BATCH_POLICY_MISSING`）。</summary>
        public static ExecutionBatchFormation Missing(string reason)
            => new(false, reason, Array.Empty<ExecutionBatchDraft>(), true);

        /// <summary>
        /// AUD-1-006 / B-010：C 桶缺策略、**且**符合「唯一明确真实 MTS PI 来源」的保守兜底条件，
        ///   但兜底所需的 **PI 权威剩余量事实未投影进求解输入**（`AUD-1-D04`，归 2号位 装载）
        ///   ⇒ 按 B-010「超出合法可用量须**显式记录未满足**、不得扩大/静默截断 Q」的保守方向，
        ///   **不凭空造批**，维持 Fail Closed 并把原因精确登记为契约待核（而非笼统的「无策略」）。
        /// 仍属 HardFailure（与 `Missing` 同类：Phase4 不得进入普通 Local Repair）。
        /// </summary>
        public static ExecutionBatchFormation PiQuantityContractPending(string reason)
            => new(false, reason, Array.Empty<ExecutionBatchDraft>(), true, IsPiContractPending: true);
    }

    /// <summary>
    /// V1_3 F-02/F-03：**PI 合法量门禁的消费形状**（1号位 消费点）。
    ///
    ///   B-009 合法量 = `min(配置 Max, `**`PI Original`**`, `**`PI Remaining`**`, `**`StageFreeEligibleQty − 同PI同Stage已占量`**`)`。
    ///   其中前两项可由 <see cref="PiRemainingFact"/> 直接得到；**后两项只有上游能给**，由本记录承载：
    ///     · <see cref="StageFreeEligibleQty"/> —— 该 (PI × Stage) 的 **Stage 合法自由可用量**；
    ///     · <see cref="AlreadyCommittedQty"/> —— **同 PI 同 Stage 已承诺 / 已形成批**的累计量（累计口径）。
    ///
    ///   ⚠ 裁决 F-02 明文：**不得以 `PiRemainingFact.PiRemainingQty` 冒充 `StageFreeEligibleQty`**
    ///     —— 前者是 PI 层面的剩余量，与「Stage 合法自由量」是**两个不同的量**，混用会静默放大可用量。
    ///   ⚠ 本记录是 1号位 侧的**消费形状**：**不是**新实体、**不是**新表、**不新增/修改任何 Core 契约字段**
    ///     （字段形态由 Owner 按既有 1↔2 合同收口；装载归 2号位 / 5号位，见 AUD-1-D04）。
    /// </summary>
    public sealed record PiStageQuantityContext(
        string ProductionInstructionNo,
        int MaterialId,
        string StageCode,
        decimal StageFreeEligibleQty,
        decimal AlreadyCommittedQty = 0m);

    /// <summary>
    /// V1_3 F-02/F-03 **接线就绪**：把 Core 侧 <see cref="PiStageQuantityBaseline"/> 行集建成
    /// `(PI 号, 物料ID, StageCode)` → <see cref="PiStageQuantityContext"/> 索引。
    ///
    /// 【为什么先落】<see cref="FormExecutionBatches"/> 的 `piStageContext` 形参收的是**单个**上下文，
    ///   而 baseline 是 (PI × 物料 × Stage) **行集** ⇒ 接线必然需要「按需求三元组取一行」这一步。
    ///   本方法即那一步（+ <see cref="ResolvePiStageContext"/>），**先落并已单测** —— 消除
    ///   「等事实覆盖率上来那天才首次写/调这段」的被动（用户 2026-10-12 指出）。
    ///   ✅ **2026-10-12 已通电**：生产入口 `PhaseTwoInitialScheduler.Schedule` 已传
    ///     `piFacts: request.PiRemainingFacts` +
    ///     `piStageContext: ResolvePiStageContext(piStageIndex, demand.ProductionInstructionNo, demand.MaterialId, demand.StartStageCode)`；
    ///     其中 `piStageIndex` 由 `BuildPiStageQuantityIndex(request.PiStageQuantityBaselines, out _)` **在建库外一次性建**。
    ///
    /// 【为什么不用 `ToDictionary`】同一 `(PI, 物料, Stage)` 出现多行时 `ToDictionary` **抛异常**；
    ///   而「取首条 / 取末条」正是 0号位 裁决 F-02 判死的缺陷（多行匹配时**静默选定一条**）。
    ///   ⇒ 本实现**不静默取任一**：撞键即把该键**从索引摘除** ⇒ 门禁按「缺 Stage 上下文」显式未满足
    ///     （Fail Closed），并把撞键经 <paramref name="ambiguousKeys"/> 留痕。
    ///
    /// 【不做任何换算】字段逐字搬运（与 <see cref="PiStageQuantityContext"/> 1:1，见 `DomainSolveRequest.cs:200-202`）；
    ///   空 PI 号 / 空 StageCode 的行**不可键控** ⇒ 跳过（这类行本就不该产出：
    ///   `DomainSolveRequest.cs:65-67` 明写「缺位置事实或自由量为 0 ⇒ 不产行」）。
    /// </summary>
    /// <param name="baselines">Core 侧 `DomainSolveRequest.PiStageQuantityBaselines`；null / 空 ⇒ 空索引。</param>
    /// <param name="ambiguousKeys">撞键（同三元组 ≥2 行）清单，供诊断留痕；这些键已从索引摘除。</param>
    internal static Dictionary<(string PiNo, int MaterialId, string StageCode), PiStageQuantityContext>
        BuildPiStageQuantityIndex(
            IReadOnlyList<PiStageQuantityBaseline>? baselines,
            out List<(string PiNo, int MaterialId, string StageCode)> ambiguousKeys)
    {
        var index = new Dictionary<(string, int, string), PiStageQuantityContext>();
        ambiguousKeys = new List<(string, int, string)>();

        if (baselines is null || baselines.Count == 0)
        {
            return index;
        }

        var seen = new HashSet<(string, int, string)>();
        foreach (var row in baselines)
        {
            if (row is null) continue;
            if (string.IsNullOrWhiteSpace(row.ProductionInstructionNo)) continue;
            if (string.IsNullOrWhiteSpace(row.StageCode)) continue;

            var key = (row.ProductionInstructionNo, row.MaterialId, row.StageCode);

            if (!seen.Add(key))
            {
                // 撞键 ⇒ **摘除**该键（不静默取任一 —— 0号位 裁决 F-02 判词同向）+ 留痕。
                if (index.Remove(key))
                {
                    ambiguousKeys.Add(key);
                }

                continue;
            }

            index[key] = new PiStageQuantityContext(
                row.ProductionInstructionNo,
                row.MaterialId,
                row.StageCode,
                row.StageFreeEligibleQty,
                row.AlreadyCommittedQty);
        }

        return index;
    }

    /// <summary>
    /// V1_3 F-02/F-03 **接线就绪**：按需求三元组从 <see cref="BuildPiStageQuantityIndex"/> 的索引取**唯一**上下文。
    /// 无索引 / 未命中 / 三元组任一为空 ⇒ `null` ⇒ 门禁 `stageContext is null` **显式未满足**
    ///   （Fail Closed；**不得**以 `PiRemainingQty` 冒充 Stage 自由量 —— 裁决 F-02 红线）。
    /// </summary>
    internal static PiStageQuantityContext? ResolvePiStageContext(
        IReadOnlyDictionary<(string PiNo, int MaterialId, string StageCode), PiStageQuantityContext>? index,
        string? productionInstructionNo,
        int materialId,
        string? stageCode)
    {
        // 2026-11-03（纯观测）：四种 null 成因分列，供定位 `PI_LEGAL_QTY_CONTRACT_PENDING`。
        if (index is null || index.Count == 0)
        {
            SolverDiagnostics.CountPiStageResolve(SolverDiagnostics.PiStageResolveMiss.IndexEmpty);
            return null;
        }
        if (string.IsNullOrWhiteSpace(productionInstructionNo))
        {
            SolverDiagnostics.CountPiStageResolve(SolverDiagnostics.PiStageResolveMiss.PiMissing);
            return null;
        }
        if (string.IsNullOrWhiteSpace(stageCode))
        {
            SolverDiagnostics.CountPiStageResolve(SolverDiagnostics.PiStageResolveMiss.StageMissing);
            return null;
        }

        if (index.TryGetValue((productionInstructionNo, materialId, stageCode), out var context))
        {
            SolverDiagnostics.CountPiStageResolve(null);
            return context;
        }

        SolverDiagnostics.CountPiStageResolve(SolverDiagnostics.PiStageResolveMiss.KeyNotFound);
        return null;
    }

    /// <summary>
    /// V1_4 NEW-04：**本 Run 内「新增 Stage 执行批」的运行累计账**（1号位 侧消费形状，**非 Core 字段、非表**）。
    ///
    /// 【为什么必须有】
    ///   <see cref="PiStageQuantityContext.AlreadyCommittedQty"/> 是**调用方传入的只读值**，
    ///   门禁对**本轮新形成的批**一无所知 ⇒ 同一 Run 内两条 C 桶需求（30、20）对同一 (PI × Stage)
    ///   先后过闸，各自单独看都合法（Stage 自由余额 40），**累计 50 却越界**（V1_4 NEW-04 判词）。
    ///   ⇒ 需要一份**逐批登记、可隔离、可回滚**的运行累计账。
    ///
    /// 【最小消费机制（不新增表、不新增平台）】
    ///   · **登记**：<see cref="Commit"/> 在批形成**合法且过闸**后按 `(PI, 物料, Stage)` **身份**累加；
    ///   · **消费**：门禁把 <see cref="Committed"/> 并入 `AlreadyCommittedQty`
    ///     （见 `ApplyPiLegalQuantityGate` / `MergeLedgerIntoStageContext`）；
    ///   · **候选试排隔离**：<see cref="Clone"/> —— 试排（`CloneOccupancy` 那一路）用克隆账，**不污染**真实账；
    ///   · **回滚**：<see cref="Mark"/> + <see cref="RollbackTo"/> —— **逆序按日志身份撤销**，
    ///     **不按数量截尾**（与 F-01 同一纪律：登记的是**身份**，不是**计数**）。
    ///
    /// 【跨 Operation 不重复扣账】
    ///   登记粒度 = **需求级批形成**（一次 `FormExecutionBatches` 至多一次 `Commit`），
    ///   与该批展开成 N 道 Operation Task **无关** ⇒ 同一批的 N 条 Task 只扣**一次**。
    ///
    /// ⚠ 权威 Stage 自由余额仍归上游（2号位 装载 / 5号位 事实）；本账只承载**本 Run 内新增批**的增量。
    /// </summary>
    public sealed class PiStageCommitLedger
    {
        private readonly Dictionary<(string Pi, int MaterialId, string Stage), decimal> _committed = new();
        private readonly List<((string Pi, int MaterialId, string Stage) Key, decimal Qty, string? DemandKey)> _journal = new();

        // ── 2026-12-16（0号位 v1.9 §6.2 / H2「释放/重建 PiStageCommit」）：**逐需求归属明细** ──
        //   原账只有 (PI × 物料 × Stage) 的**聚合**累计：同一键上多个需求的登记被加在一起，
        //   Phase5 局部撤销某个需求时**无从知道该扣多少**（按净量直接减会误扣同键其它需求）。
        //   故登记时同时记下「这笔量属于哪个需求」，键 = `LogicalDemandKey`
        //   （与四本共享供给账的 Parent、Task.SourceDraftId **同一身份口径**）。
        //   ⚠ 纯增量：不传 demandKey 时本表不写，聚合账与日志行为逐字不变。
        private readonly Dictionary<string, Dictionary<(string Pi, int MaterialId, string Stage), decimal>> _byDemand =
            new(StringComparer.Ordinal);

        /// <summary>该 (PI × 物料 × Stage) 在本 Run 内**已形成批**的累计量（无记录 ⇒ 0）。</summary>
        public decimal Committed(string pi, int materialId, string stage)
            => _committed.TryGetValue((pi, materialId, stage), out var v) ? v : 0m;

        /// <summary>已登记身份条目数（= 日志长度；供测试与诊断）。</summary>
        public int JournalLength => _journal.Count;

        /// <summary>
        /// 按身份登记一批已形成的量（非正量不登记）。
        /// <para><paramref name="demandKey"/>（2026-12-16，v1.9 H2）：本笔登记所属需求的
        /// `LogicalDemandKey`。传入即同时记**逐需求归属**，供 Phase5 局部撤销时精确扣回；
        /// 不传（null/空）⇒ 只记聚合账，行为与改前逐字一致。</para>
        /// </summary>
        public void Commit(string pi, int materialId, string stage, decimal qty, string? demandKey = null)
        {
            if (qty <= 0m) return;

            var key = (pi, materialId, stage);
            _committed[key] = Committed(pi, materialId, stage) + qty;
            _journal.Add((key, qty, demandKey));

            if (!string.IsNullOrEmpty(demandKey))
            {
                if (!_byDemand.TryGetValue(demandKey!, out var perKey))
                {
                    perKey = new Dictionary<(string Pi, int MaterialId, string Stage), decimal>();
                    _byDemand[demandKey!] = perKey;
                }
                perKey[key] = perKey.TryGetValue(key, out var pv) ? pv + qty : qty;
            }

            SolverDiagnostics.CountPiStageLedgerCommit();
        }

        /// <summary>当前日志水位（供候选试排 / 需求未落定时精确回滚）。</summary>
        public int Mark() => _journal.Count;

        /// <summary>
        /// 回滚到水位：**逆序按身份**撤销该水位之后的全部登记（**不截尾、不按数量**）。
        /// 与 <see cref="Mark"/> 成对使用；水位 ≥ 日志长度时为空操作。
        /// </summary>
        public void RollbackTo(int mark)
        {
            if (mark < 0) mark = 0;
            if (mark >= _journal.Count) return;

            for (var i = _journal.Count - 1; i >= mark; i--)
            {
                var (key, qty, demandKey) = _journal[i];
                var remain = _committed[key] - qty;
                if (remain == 0m) _committed.Remove(key); else _committed[key] = remain;

                // 逐需求归属与聚合账**同笔对称扣回**（v1.9 H2）：否则撤销后归属明细虚高，
                //   Phase5 再按它扣就会把别人的量扣掉。
                if (!string.IsNullOrEmpty(demandKey)
                    && _byDemand.TryGetValue(demandKey!, out var perKey)
                    && perKey.TryGetValue(key, out var pv))
                {
                    var left = pv - qty;
                    if (left > 0m) perKey[key] = left; else perKey.Remove(key);
                    if (perKey.Count == 0) _byDemand.Remove(demandKey!);
                }

                _journal.RemoveAt(i);
            }
            SolverDiagnostics.CountPiStageLedgerRollback();
        }

        /// <summary>
        /// **只读快照**（2026-12-09，0号位 v2.30 §G6）：把当前累计账摊平成
        /// `"PI|MaterialId|Stage" → 累计量`，供诊断检查点保全。
        /// <para>只读：不登记、不回滚、不改内部字典；键序由调用方再排，保证可重放。</para>
        /// </summary>
        public Dictionary<string, decimal> Snapshot()
        {
            var snapshot = new Dictionary<string, decimal>(_committed.Count, StringComparer.Ordinal);
            foreach (var kv in _committed)
            {
                snapshot[kv.Key.Pi + "|" + kv.Key.MaterialId + "|" + kv.Key.Stage] = kv.Value;
            }

            return snapshot;
        }

        /// <summary>
        /// **逐需求归属只读快照**（2026-12-16，0号位 v1.9 §6.2 / H2）：
        /// `LogicalDemandKey → [(PI, 物料, Stage, 该需求在该键上的累计量)]`。
        /// <para>Phase5 局部撤销某需求时据此**精确扣回**它自己那几笔，不动同键其它需求。
        /// 只读：不登记、不回滚、不改内部字典。</para>
        /// <para>⚠ 与 <see cref="Snapshot"/> 的关系：本表逐需求求和 == 聚合账（同笔登记、同笔回滚）。
        /// 未传 demandKey 的登记**不在本表**（历史调用方 / 测试夹具），此时聚合账仍完整。</para>
        /// </summary>
        public Dictionary<string, List<(string Pi, int MaterialId, string Stage, decimal Qty)>> SnapshotByDemand()
        {
            var snapshot = new Dictionary<string, List<(string Pi, int MaterialId, string Stage, decimal Qty)>>(
                _byDemand.Count, StringComparer.Ordinal);
            foreach (var kv in _byDemand)
            {
                var rows = new List<(string Pi, int MaterialId, string Stage, decimal Qty)>(kv.Value.Count);
                foreach (var e in kv.Value) rows.Add((e.Key.Pi, e.Key.MaterialId, e.Key.Stage, e.Value));
                snapshot[kv.Key] = rows;
            }

            return snapshot;
        }

        /// <summary>候选试排隔离：深拷贝一份独立账（试排的登记不污染真实账）。</summary>
        public PiStageCommitLedger Clone()
        {
            var copy = new PiStageCommitLedger();
            copy._journal.AddRange(_journal);
            foreach (var kv in _committed) copy._committed[kv.Key] = kv.Value;
            foreach (var kv in _byDemand)
            {
                var perKey = new Dictionary<(string Pi, int MaterialId, string Stage), decimal>(kv.Value.Count);
                foreach (var e in kv.Value) perKey[e.Key] = e.Value;
                copy._byDemand[kv.Key] = perKey;
            }
            return copy;
        }
    }

    /// <summary>
    /// V1_3 F-02/F-03：**B-009 统一合法量门禁**（1号位 消费点，批形成前执行）。
    ///
    /// 返回 `null` ⇒ 通过（或本需求**无明确 PI 来源** ⇒ B-009 的 PI 量限**不适用**）。
    /// 返回非 `null` ⇒ 拒绝原因 —— 调用方按既有「显式未满足 / 契约问题」机制 Fail Closed，**不得静默截断 Q**。
    ///
    /// 判定顺序（任一不满足即拒，且**不猜测、不取首条**）：
    ///   ① **PI 权威行必须唯一** —— 0 行 = 事实缺失；≥2 行 = **来源不唯一**（裁决 F-02「来源不唯一」）。
    ///      唯一性键 = `ProductionInstructionNo × MaterialId × **FactoryId**`（V1_4 NEW-03 补充：
    ///      同一 PI 号在不同工厂是**不同的 PI 源**，只按 PI 号 + 物料匹配会把异厂行算成本厂来源
    ///      ⇒ 判定「来源不唯一」或更糟地**误用异厂剩余量**；异厂行**不得**被当作本厂 PI 权威行）。
    ///   ② **Stage 位置必须可信** —— 上下文缺失 / PI 或物料不匹配 / `StageCode` 为空 /
    ///      **`StageCode` 不是本需求当前目标 Stage** ⇒ **位置未知 / 错 Stage**，显式未满足
    ///      （裁决 F-02「位置未知须显式未满足」；V1_4 NEW-03「只检查非空」即缺陷）。
    ///   ③ 合法量 = `min(PI Original, PI Remaining, StageFreeEligibleQty − 已占量)`；
    ///      需求量 **严格大于** 合法量 ⇒ 越限（**边界相等合法**，且**绝不静默截断到合法量**）。
    ///
    /// 【`configuredMax` 形参：**生产态无生产者**，**禁止**从 `BatchPolicy` 投影（2026-10-14 S1-01 整改）】
    ///   本形参是**通用硬上限接缝**，其**唯一合法**用途是承载某条**真实硬**上限。
    ///   ⚠ `BatchPolicy.MaxExecutionBatchQty` 是**经济**单批偏好（**软目标** —— 2026-10-12 已生效
    ///     有限产能 v1.9 / 1号位 v1.8），**禁止**把它传进本形参。
    ///     依据：0号位《APS V1｜1～5号位联合代码审核报告 v1.0》§4 **S1-01（P0 CONFIRMED）** 逐字：
    ///     「经济Max仍参与PI批量硬数量校验……**在硬PI闸和合批合法性闸排除经济Max**；软Max仅进入有界候选评分。」
    ///   现行**全部**生产调用点均显式传 `null` —— `ApplyPiLegalQuantityGate` 的单批口径与需求累计口径、
    ///     `TryFormConservativePiBatch`（B-010 兜底）⇒ 生产态本形参**恒 `null`**，不参与任何判定。
    ///   【V1_4 NEW-01 历史口径 —— 仅作背景，**勿据此恢复投影**】
    ///     旧实现按**单批**口径传 `Policy.MaxExecutionBatchQty`（判词称「单批上限」）；但无论单批还是累计口径，
    ///     **经济 Max 都不得成为硬判据**。✅ **2026-10-14 合批侧已补齐**（0号位《正式回复 v2.0》§二 S1-01 ④）：
    ///     「软 Max 仅进入有界候选评分」现**两侧均成立** —— 拆批侧 `CompareBatchPlans` → `EconomicDeviation`（R-2）
    ///     与合批侧 `PreferStageMerge` ④.5（同一助手 `EconomicDeviationForQty`，同层同序）**均已消费**
    ///     经济 Min/Max/Preferred；**真空档已消除**。**仍不得**据此把本形参恢复投影。
    ///
    /// ⚠ 本方法**不读** `Policy` 的任何其他业务旧列，也不以任何默认值顶替缺失量。
    /// </summary>
    /// <summary>
    /// 0号位 v1.7 Q4（2026-11-19）：**PI/Stage 合法整数可排量上限**（合法部分排的基数）。
    ///
    /// 语义：
    ///   · 返回 `null` ⇒ **不截断**（无 PI 号 / 目标本身合法 / 或原因是 `PI_LEGAL_QTY_CONTRACT_PENDING`）；
    ///   · 返回**整数** ⇒ 本次最多可排这么多（`floor(真实剩余硬上限)`），调用方按它降执行量、差额走正常未排。
    ///
    /// 【为什么不复制上限公式】上限 = `min(PI Original, PI Remaining, StageFree − 同PI同Stage已占, 配置 Max)`，
    ///   以及「PI 行唯一 / Stage 位置可信 / 目标 Stage 一致」等前置 —— 全部已在
    ///   <see cref="EvaluatePiLegalQuantityGate"/> 里逐条实现。此处**复用同一门禁**做有界二分
    ///   （`log2(Q)` 次调用，Q 为整数目标；单需求级、每需求一次，成本可忽略），
    ///   保证「截断口径」与「硬门禁口径」**永远不会两套**。
    ///   单调性成立：某整数 q 合法 ⇒ 任何 q' ≤ q 也合法（上限判据是 `quantity > cap`）。
    ///   只有**纯粹量超**（`PI_LEGAL_QTY_OVER_LIMIT`）才二分；合同前置缺陷一律返回 null，交原 Fail Closed 处理。
    /// </summary>
    /// <summary>
    /// 2026-11-26（0号位 M04「PI_LEGAL_QTY_OVER_LIMIT 证据未足」）：把合法量上限的**三项构成**逐项写出，
    ///   并**点名哪一项最紧**。旧报文只给「min 结果」，读的人无法区分「PI 真没量」与
    ///   「Stage 自由量被他处占用」——这两件事业务处置完全不同。
    ///
    /// <para>本方法**只做描述、不做判定**：判定仍由 <see cref="EvaluatePiLegalQuantityGate"/> 负责，
    ///   两处用的是**同一组字段**（`PiRemainingFact.PiQuantity` / `PiRemainingQty` /
    ///   `PiStageQuantityContext.StageFreeEligibleQty` / `AlreadyCommittedQty`），不另算一套。</para>
    ///
    /// <para>任一项取不到（无 PI 权威行 / 无 Stage 上下文 / 多行不唯一）⇒ 返回 null，
    ///   由调用方保留旧报文——**不猜、不补 0**。</para>
    /// </summary>
    private static string? DescribePiLegalCapComponents(
        string? productionInstructionNo,
        int materialId,
        int factoryId,
        IReadOnlyList<PiRemainingFact>? piFacts,
        PiStageQuantityContext? stageContext)
    {
        if (string.IsNullOrWhiteSpace(productionInstructionNo)) return null;
        if (piFacts is null || stageContext is null) return null;

        PiRemainingFact? unique = null;
        var matched = 0;
        foreach (var f in piFacts)
        {
            if (string.Equals(f.ProductionInstructionNo, productionInstructionNo, StringComparison.Ordinal)
                && f.MaterialId == materialId
                && f.FactoryId == factoryId)
            {
                matched++;
                unique ??= f;
            }
        }

        if (matched != 1) return null;   // 0 行/多行 ⇒ 不描述（该情形由门禁另出「契约待核」文本）

        var stageFree = stageContext.StageFreeEligibleQty - stageContext.AlreadyCommittedQty;
        if (stageFree < 0m) stageFree = 0m;

        var pi = unique!;
        var cap = pi.PiQuantity;
        var tightest = "PI Original";
        if (pi.PiRemainingQty < cap) { cap = pi.PiRemainingQty; tightest = "PI Remaining"; }
        if (stageFree < cap) { cap = stageFree; tightest = "Stage 合法自由（自由 − 同PI同Stage已占）"; }

        return $"三项分解：PI Original={pi.PiQuantity:G29}、PI Remaining={pi.PiRemainingQty:G29}、"
               + $"Stage 合法自由={stageFree:G29}"
               + $"（Stage {stageContext.StageCode}：自由 {stageContext.StageFreeEligibleQty:G29}"
               + $" − 同PI同Stage已占 {stageContext.AlreadyCommittedQty:G29}）"
               + $"；**最紧项={tightest}**（= {cap:G29}）";
    }

    internal static decimal? ResolvePiLegalIntegerCapOrNull(
        decimal targetQuantity,
        string? productionInstructionNo,
        int materialId,
        int factoryId,
        string? targetStageCode,
        IReadOnlyList<PiRemainingFact>? piFacts,
        PiStageQuantityContext? stageContext)
    {
        if (string.IsNullOrWhiteSpace(productionInstructionNo)) return null;
        if (targetQuantity <= 0m) return null;

        var top = decimal.Floor(targetQuantity);
        if (top <= 0m) return null;

        var reasonAtTop = EvaluatePiLegalQuantityGate(
            top, productionInstructionNo, materialId, factoryId, targetStageCode, piFacts, stageContext, null);
        if (reasonAtTop is null) return null;                                   // 目标合法 ⇒ 不截断
        if (!reasonAtTop.StartsWith("PI_LEGAL_QTY_OVER_LIMIT", StringComparison.Ordinal))
        {
            return null;                                                        // 合同前置缺陷 ⇒ 交原分支 Fail Closed
        }

        // 有界二分：最大合法整数 q ∈ [0, top)（top 已判非法）。
        decimal lo = 0m;
        decimal hi = top - 1m;
        while (lo < hi)
        {
            var mid = decimal.Ceiling((lo + hi) / 2m);
            var reason = EvaluatePiLegalQuantityGate(
                mid, productionInstructionNo, materialId, factoryId, targetStageCode, piFacts, stageContext, null);
            if (reason is null) lo = mid;
            else hi = mid - 1m;
        }

        return lo;
    }

    internal static string? EvaluatePiLegalQuantityGate(
        decimal quantity,
        string? productionInstructionNo,
        int materialId,
        int factoryId,
        string? targetStageCode,
        IReadOnlyList<PiRemainingFact>? piFacts,
        PiStageQuantityContext? stageContext,
        decimal? configuredMax)
    {
        // 无明确 PI 来源 ⇒ B-009 的 PI 量限不适用（与 B-010 末句「无明确 PI 来源不适用该兜底」同向）。
        if (string.IsNullOrWhiteSpace(productionInstructionNo)) return null;
        if (quantity <= 0m) return null;

        var piNo = productionInstructionNo!;

        // ── ① 唯一性：禁止取首条（V1_4 NEW-03：唯一性键含工厂，异厂行不得算作本厂 PI 来源）──
        PiRemainingFact? unique = null;
        var matched = 0;
        if (piFacts is not null)
        {
            foreach (var f in piFacts)
            {
                if (string.Equals(f.ProductionInstructionNo, piNo, StringComparison.Ordinal)
                    && f.MaterialId == materialId
                    && f.FactoryId == factoryId)
                {
                    matched++;
                    unique ??= f;
                }
            }
        }

        if (matched == 0)
        {
            return $"PI_LEGAL_QTY_CONTRACT_PENDING：需求 PI={piNo} × 物料 {materialId} × 工厂 {factoryId}"
                 + " 在求解输入中找不到 PI 权威行"
                 + "（PI Original / PI Remaining 不可得；**异厂同号 PI 不作本厂来源**）⇒ 无法判定合法量，显式未满足";
        }

        if (matched > 1)
        {
            return $"PI_LEGAL_QTY_CONTRACT_PENDING：需求 PI={piNo} × 物料 {materialId} × 工厂 {factoryId}"
                 + $" 匹配到 {matched} 行 PI 权威事实"
                 + "⇒ 来源**不唯一**，不得任取其一，显式未满足";
        }

        var pi = unique!;

        // ── ② Stage 位置可信性 ──
        if (stageContext is null)
        {
            return $"PI_LEGAL_QTY_CONTRACT_PENDING：需求 PI={piNo} × 物料 {materialId} 缺 Stage 合法自由量上下文"
                 + "⇒ **位置未知**，不得以 PI Remaining 冒充 Stage 自由量（F-02），显式未满足";
        }

        if (!string.Equals(stageContext.ProductionInstructionNo, piNo, StringComparison.Ordinal)
            || stageContext.MaterialId != materialId)
        {
            return "PI_LEGAL_QTY_CONTRACT_PENDING：Stage 合法自由量上下文与需求不匹配"
                 + $"（上下文 PI={stageContext.ProductionInstructionNo} × 物料 {stageContext.MaterialId}，"
                 + $"需求 PI={piNo} × 物料 {materialId}）⇒ 位置不可信，显式未满足";
        }

        if (string.IsNullOrWhiteSpace(stageContext.StageCode))
        {
            return $"PI_LEGAL_QTY_CONTRACT_PENDING：需求 PI={piNo} 的 Stage 合法自由量**缺 StageCode**"
                 + "⇒ 位置未知，显式未满足";
        }

        // ── ②b V1_4 NEW-03：**必须是本需求当前目标 Stage 的余额**，不是「随便哪个非空 Stage」──
        //   旧实现只判 `StageCode` 非空 ⇒ 当前批属于 STAGE2、却把 STAGE1 的 100 自由量当成可用量
        //   （STAGE2 实际只剩 10）⇒ 数量闸门**被错误放行**。⇒ 目标 Stage 身份**强制一致性校验**。
        //   目标 Stage 来源 = 本需求 `StartStageCode`（批形成发生在 Routing 展开**之前**，故需求级起点
        //   即该批的 Stage 身份；更细的逐工序 Stage 身份属 1↔2 事实身份契约，见回执归口）。
        if (string.IsNullOrWhiteSpace(targetStageCode))
        {
            return $"PI_LEGAL_QTY_CONTRACT_PENDING：需求 PI={piNo} 的目标 Stage 未知"
                 + "（需求 StartStageCode 为空，无法确定本批 Stage 身份）⇒ 位置未知，显式未满足";
        }

        if (!string.Equals(stageContext.StageCode, targetStageCode, StringComparison.Ordinal))
        {
            return $"PI_LEGAL_QTY_CONTRACT_PENDING：Stage 合法自由量上下文**不是本需求目标 Stage**"
                 + $"（上下文 Stage={stageContext.StageCode}，需求目标 Stage={targetStageCode}）"
                 + "⇒ **错 Stage**，位置不可信，显式未满足";
        }

        // ── ③ 合法量 = min(配置 Max, PI Original, PI Remaining, StageFree − 同PI同Stage已占) ──
        var stageFree = stageContext.StageFreeEligibleQty - stageContext.AlreadyCommittedQty;
        if (stageFree < 0m) stageFree = 0m;

        var cap = pi.PiQuantity;
        if (pi.PiRemainingQty < cap) cap = pi.PiRemainingQty;
        if (stageFree < cap) cap = stageFree;
        if (configuredMax.HasValue && configuredMax.Value < cap) cap = configuredMax.Value;

        if (quantity > cap)
        {
            return $"PI_LEGAL_QTY_OVER_LIMIT：需求量 {quantity} 超出合法可用量 {cap}"
                 + $"（= min(PI Original {pi.PiQuantity}, PI Remaining {pi.PiRemainingQty},"
                 + $" Stage 合法自由 {stageFree}［Stage {stageContext.StageCode}：自由 {stageContext.StageFreeEligibleQty}"
                 + $" − 同PI同Stage已占 {stageContext.AlreadyCommittedQty}］"
                 + (configuredMax.HasValue ? $", 配置 Max {configuredMax.Value}" : string.Empty)
                 + "））⇒ 按 B-009/B-010 显式记录未满足，**不静默截断 Q**";
        }

        return null;
    }

    /// <summary>
    /// 执行批形成（P0-01/P0-02）—— 0号位 指定链路的第一环：`Free Slice → Batch Policy → 1..N ExecutionBatchDraft`。
    ///
    /// 硬约束（任何策略都不得推翻）：
    ///   · A/B（`IsContinuation` / `NoSplitMerge`）⇒ **恒 1 批**（v1.6 NoSplitMerge；Phase4 P0_07 同向）。
    ///   · C 桶**缺策略**（`policy == null`）⇒ **`IsLegal=false` / `IsMissingPolicy=true`**
    ///     （`BATCH_POLICY_MISSING`，P0-01）—— **不再**回落成「不拆、恒 1 批」。
    ///
    /// 批数裁决见 <see cref="DecideExecutionBatchPlan"/>（**合法批域**：Min / Max / AllowSplit）。
    ///   **无合法批方案 ⇒ 返回 `IsLegal=false`**（调用方 fail-closed），**绝不产出非法批**。
    ///
    /// 数量切分：各批**逐分不丢**（前 N-1 批向下取整到 4 位小数，末批取余数）——
    ///   保证 `Σ NetOutputQty = 需求 NetOutputQty`、`Σ PlannedProcessQty = 需求 PlannedProcessQty`。
    /// 切分后**逐批复核** `[Min, Max]`（四舍五入可能把边界批推出域）⇒ 越域即判冲突，**不静默放行**；
    ///   **但**批数由更高优先级规则定死时（A/B 恒 1 批 / 缺策略恒 1 批）**不复核** ——
    ///   该批数量不受策略 Min/Max 管辖，据策略判越界会把合法批误杀（A/B 的 `NoSplitMerge` 硬约束优先于策略）。
    /// </summary>
    public static ExecutionBatchFormation FormExecutionBatches(
        LogicalProductionDemand demand,
        BatchPolicyRuleSnapshot? policy,
        IReadOnlyList<PiRemainingFact>? piFacts = null,        // AUD-1-006 / B-010：PI 权威事实（**当前调用方未投影 ⇒ null**，见 AUD-1-D04）
        PiStageQuantityContext? piStageContext = null,          // V1_3 F-02/F-03：Stage 合法自由量上下文（**当前调用方未投影 ⇒ null**）
        PiStageCommitLedger? piStageLedger = null)              // V1_4 NEW-04：本 Run 新增 Stage 批的运行累计账（可选；未传 ⇒ 退化为逐需求独立判定）
    {
        var plan = DecideExecutionBatchPlan(demand, policy);
        if (!plan.IsLegal)
        {
            // ── AUD-1-006（0号位 2026-10-10《APS_V1_2_20261010.md》§3，P0/CONFIRMED）──
            //   B-010 条件化保守兜底：**仅**「唯一明确真实 MTS PI 来源、Stage 合法自由量可靠、
            //   且 Policy **完全无匹配**」的 C 桶，允许按 Q_C 一次性保守组织一个 Stage 执行批候选，
            //   受 PI 量限；**不能普遍一律 Fail Closed**。⇒ 缺策略时先评估该分支，再决定是否 Fail Closed。
            //   ⚠ 2026-11-02 补：**无 PI** 的完全缺配 C 桶另按 v1.15 §1320 走「合法无 PI 来源」软 Preferred
            //     路径（同样是本方法内、同样只出 1 批 Q_C，但**不进** PI 量门禁）。见方法内注释。
            //   ⚠ 「已有配置无效」**不得**冒充「无匹配」（B-010 末句）—— 本分支只在 `IsMissingPolicy`
            //     （= 精确匹配与（已删除的）Material 级默认均未命中）时进入；`IsMissingPolicy=false`
            //     的 `BATCH_POLICY_CONFLICT` 一律走原路径，不适用兜底。
            if (plan.IsMissingPolicy)
            {
                var b010 = TryFormConservativePiBatch(demand, piFacts, piStageContext, piStageLedger);
                if (b010 is not null)
                {
                    return b010;
                }
            }

            // P0-01：缺策略（`BATCH_POLICY_MISSING`）与冲突（`BATCH_POLICY_CONFLICT`）分列，供出口给不同 Reason。
            if (plan.IsMissingPolicy)
            {
                return ExecutionBatchFormation.Missing(plan.ConflictReason!);
            }

            // ── 2026-11-25（0号位 v1.5 请裁1 → **A 方向**）：PI 契约缺口**不得被计为 Batch 策略冲突** ──
            //   逐字：「采用 A 的语义分账，但限定为既有决策说明/技术诊断载体内逐 Demand+Stage+PI+完整键记录
            //   `PI_LEGAL_QTY_CONTRACT_PENDING`，明确策略 Valid 而 PI 事实未证。保留当前技术出口码兼容，
            //   不改冻结 15 码……汇总必须单列、**不能计为实际 Batch 策略冲突**」。
            //   ⇒ 出口码仍是 `BATCH_POLICY_CONFLICT`（冻结值域不变），但**结构化标记**出来，供上层单列统计。
            if (plan.ConflictReason?.StartsWith("PI_LEGAL_QTY_CONTRACT_PENDING", StringComparison.Ordinal) == true)
            {
                return ExecutionBatchFormation.ConflictPiContractPending(plan.ConflictReason!);
            }

            return ExecutionBatchFormation.Conflict(plan.ConflictReason!);
        }

        // V1_3 F-03：正常 Policy 路径同样过 B-009 统一合法量门禁（不再只给 B-010 兜底装门禁）。
        return ApplyPiLegalQuantityGate(
            demand, piFacts, piStageContext,
            BuildBatchFormation(demand, policy, plan.Count),
            piStageLedger);
    }

    /// <summary>
    /// V1_3 F-03：把 B-009 合法量门禁套到**正常 Policy 路径**产出的批上。
    ///
    /// 【为什么「输入已投影」才强制、「输入未投影」不拦截】
    ///   `piFacts is null` ⇒ B-009 的输入（PI Original / PI Remaining）**整体未投影进求解** ⇒ 门禁**不可评估**。
    ///   此时按 Fail Closed 会把**每一条 PI 来源需求**都拦下 ⇒ 求解器产出 0 Task ——
    ///   这不是任何冻结文档要求的规则，而是**发明**一条新失败模式（0号位 §8「不要求重新冻结业务」）。
    ///   ⇒ 未投影时**不拦截**，但用 <see cref="SolverDiagnostics"/> 计数器**显式登记缺口**（可观测、不静默）。
    ///   反之，**输入一旦投影，门禁即强制**：唯一性 / Stage 位置 / 合法量任一不满足 ⇒ Fail Closed。
    ///   ⚠ **生产态可达性（2026-10-12 已变更，以本段为准；上一版此处写「当前不可达」已过期）**：
    ///     · **接线前**：调用点传 `piFacts: null` ⇒ 生产态本门禁**不可达**、缺口归 2号位 装载（AUD-1-D04），
    ///       1号位 当时**不宣称** B-009 生产态已达标（不降目标、如实陈述）。
    ///     · **2026-10-12 已通电**：调用点改传 `request.PiRemainingFacts` + `ResolvePiStageContext(...)`
    ///       （见 `Schedule` 内 `FormExecutionBatches` 调用）⇒ 生产态**已可达且强制**。
    ///     · ⚠ 且 `DomainSolveRequest.PiRemainingFacts` 的 Core 默认是**空列表（非 null）**、生产**唯一**构造点
    ///       `PeggingOrchestrator.cs:358` 恒投影 ⇒ 上面那条 `piFacts is null` 早退在**生产不可达**；
    ///       「整体未投影」的表现是**全量拦截**，不是 `Unevaluated`（后者恒 0，**非 0 即异常**）。
    /// </summary>
    private static ExecutionBatchFormation ApplyPiLegalQuantityGate(
        LogicalProductionDemand demand,
        IReadOnlyList<PiRemainingFact>? piFacts,
        PiStageQuantityContext? stageContext,
        ExecutionBatchFormation formation,
        PiStageCommitLedger? ledger)
    {
        if (!formation.IsLegal) return formation;

        // ── V1_4 NEW-02：**A/B 既存 MES 执行批不参加普通拆合批** ⇒ B-009 的
        //   「**新增** Stage 执行批」数量闸门**不适用** ──
        //   判词（本号位核对：**成立**）：`DecideExecutionBatchPlan` 对 A/B 正确返回 `Legal(1)`（恒 1 批、
        //   不受策略 Min/Max 管辖），但 `FormExecutionBatches` 的正常路径**没有任何 A/B 前置排除**就调用本方法
        //   ⇒ 配置 Max 小于连续量、或 PI/Stage 事实已投影时，会**错误改写既存执行身份与数量**
        //     （把 A/B 的既存批判成 Conflict ⇒ 既存执行批消失 = 比「数量不对」更重的后果）。
        //   ⇒ 与 `DecideExecutionBatchPlan` 同一判据、同一处豁免：`IsContinuation || NoSplitMerge` 直接放行。
        //   ⚠ C 桶仍严格限量（本方法对 C 桶的全部判据不变）。
        if (demand.IsContinuation || demand.NoSplitMerge) return formation;

        if (piFacts is null)
        {
            SolverDiagnostics.CountPiLegalQuantityGateUnevaluated();
            return formation;
        }

        // ── 2026-10-22：**数量权威分级**（2号位 回执 §二 落码 `LogicalProductionDemand.QuantityAuthority`）──
        //   为什么：客户订单行（B-01 身份闸门 `OrderType='SALES_ORDER'`）也带 `MTS_InstructionNo`，
        //     但其数量边界取 `[Order].Quantity` —— 按「有 PI 号」一律进门禁会把这批需求误判成 PI 量不足。
        //   取值语义（逐字大写，见 `QuantityAuthorityValues`）：
        //     · `MTS_PI`     ⇒ 本门禁全套（**与整改前逐字相同**）
        //     · `ORDER_ONLY` ⇒ 按 B-010「合法无 PI 规划需求」处理，不进本门禁（PI 号本身仍随下发保留，由 2号位 负责）
        //     · `NONE`       ⇒ 需求不带 PI 号 ⇒ `EvaluatePiLegalQuantityGate` 首行已返回 null，此处不必另判
        //     · `null`       ⇒ 我方**尚未填**（过渡期）⇒ **沿用现状**（有 PI 号就走门禁），不因缺值把需求判死
        //   ⚠ **`ORDER_ONLY` 不得在「本 Run 的 PI 权威事实集整体为空」时生效**：
        //     事实集为空 / 装载链没跑时，**每一条**带 PI 号的需求都会被分类成 `ORDER_ONLY`；
        //     照单放行 = 整道硬门禁被静默关掉 = **降低目标**。
        //     ⇒ 事实集为空 ⇒ 拒绝采信 `ORDER_ONLY`，回落到「有 PI 号就走门禁」（Fail Closed），并单列计数。
        //     【口径分歧不代裁】「ORDER_ONLY 是否算无 PI」归 0号位（2号位 已提请）；本处只保证**不因此放松**。
        var authority = demand.QuantityAuthority;
        if (string.Equals(authority, QuantityAuthorityValues.OrderOnly, StringComparison.Ordinal))
        {
            if (piFacts.Count == 0)
            {
                SolverDiagnostics.CountPiLegalQuantityGateOrderOnlyRejectedEmptyFacts();
            }
            else
            {
                SolverDiagnostics.CountPiLegalQuantityGateSkippedOrderOnly();
                return formation;
            }
        }

        // V1_4 NEW-03：目标 Stage = 本需求 `StartStageCode`（批形成在 Routing 展开之前 ⇒ 需求级起点即批的 Stage 身份）。
        var piNo = demand.ProductionInstructionNo;
        var targetStage = demand.StartStageCode;

        // V1_4 NEW-04：把**本 Run 已形成批**的累计量并入 Stage 已占量（试排隔离由调用方用克隆账保证）。
        var effectiveStage = MergeLedgerIntoStageContext(stageContext, ledger, piNo, demand.MaterialId, targetStage);

        // ── ① **单批口径**：逐批核对 `min(PI Original, PI Remaining, StageFree − 同PI同Stage已占)` ──
        //   V1_4 NEW-01 判词（本号位核对：**成立**）：旧实现把 `Σ各批 NetOutputQty` 当成 `quantity`
        //   又传入 `policy.MaxExecutionBatchQty` ⇒ 配置 Max（单批上限）被误用成**整条需求的总量上限**
        //   ⇒ Q=60 / AllowSplit / Max=30 的**合法** 2×30 被判 `PI_LEGAL_QTY_OVER_LIMIT`（合法方案 → Conflict/0 批）。
        //
        //   ── 2026-10-14 S1-01 整改 ──
        //   依据：0号位《APS V1｜1～5号位联合代码审核报告 v1.0》§4 **S1-01（P0 CONFIRMED）**，判词逐字：
        //     「**经济Max仍参与PI批量硬数量校验**……冻结：2026-10-12已生效有限产能v1.9/1号位v1.8，
        //      **经济Min/Max/Preferred都是软目标**；PI Original、ERP Remaining、Stage净自由、真实资源约束
        //      另作硬限制……**最小整改**：保留PI Original/Remaining/StageFree硬门禁；在硬PI闸和合批合法性闸
        //      **排除经济Max**；软Max仅进入有界候选评分。」
        //   ⇒ 本路径**不再**把 `policy.MaxExecutionBatchQty` 投影进门禁（改传 `configuredMax: null`）：
        //     · `MaxExecutionBatchQty` 是**经济**单批偏好（软目标，与 `MinExecutionBatchQty` /
        //       `PreferredBatchQty` 同族），**不是**物理硬上限；
        //     · 硬上限**只有** PI Original / PI Remaining / Stage 净自由（− 同PI同Stage已占）；
        //     · 经济 Max 的偏离量仍由**软层**如实比较（`CompareBatchPlans` → `EconomicDeviation`，R-2），
        //       仅影响**合法方案之间**的排序，**不**在此判 `PI_LEGAL_QTY_OVER_LIMIT`、**不**产生 Conflict。
        //   ⚠ 不得据「本函数旧注释写着 Max 是硬上限」否定 2026-10-12 已生效冻结（0号位 判词逐字同向）。
        foreach (var b in formation.Batches)
        {
            var reasonBatch = EvaluatePiLegalQuantityGate(
                b.NetOutputQty, piNo, demand.MaterialId, demand.FactoryId, targetStage,
                piFacts, effectiveStage, configuredMax: null);

            if (reasonBatch is not null)
            {
                SolverDiagnostics.CountPiLegalQuantityGateBlocked();
                return ExecutionBatchFormation.Conflict(reasonBatch);
            }
        }

        // ── ② **需求累计口径**：`Σ各批` vs PI / Stage 合法自由总量 —— **不含配置 Max**（NEW-01）──
        //   PI Original / PI Remaining / StageFree − 同PI同Stage已占（含本 Run 新增批）是**总量**口径，
        //   必须在 Σ 上核对，否则拆成 N 批即可逐批绕过总量上限。
        decimal total = 0m;
        foreach (var b in formation.Batches)
        {
            total += b.NetOutputQty;
        }

        var reason = EvaluatePiLegalQuantityGate(
            total, piNo, demand.MaterialId, demand.FactoryId, targetStage,
            piFacts, effectiveStage, configuredMax: null);

        if (reason is not null)
        {
            SolverDiagnostics.CountPiLegalQuantityGateBlocked();
            return ExecutionBatchFormation.Conflict(reason);
        }

        // ── 过闸 ⇒ 登记本 Run 新增 Stage 批的累计占用（NEW-04）──
        //   登记粒度 = **需求级批形成**（不是逐 Operation）⇒ 同一批展开成 N 条 Task 只扣**一次**。
        if (ledger is not null && !string.IsNullOrWhiteSpace(piNo) && !string.IsNullOrWhiteSpace(targetStage))
        {
            // v1.9 H2：带上需求身份，供 Phase5 局部撤销时精确扣回（不改变聚合账数值）。
            ledger.Commit(piNo!, demand.MaterialId, targetStage!, total, demand.LogicalDemandKey);
        }

        // 2026-10-12（应 2号位《门禁通电接线回执》§三）：**有策略路径的「放行」也必须有计数器**。
        //   不补则「放行」档**只在缺策略库态**（走 B-010 兜底）读得出来 ⇒ 3号位 修好 ⑧块、C 桶改走本路径的
        //   那一刻，该验收指标**当场失效**（陷阱式指标）；且「放行 = 评估总数 − 拦截」推不出 ——
        //   评估总数无计数器（`Unevaluated` 只记 null 早退，不是总数）。
        //   口径：**本方法完整评估后过闸**才 +1；上面三条早退（`!IsLegal` / A/B 豁免 / `piFacts is null`）
        //   **不计** —— 它们不是「放行」，是「门禁不适用」。纯观测、不参与任何业务判定。
        SolverDiagnostics.CountPiLegalQuantityGatePassed();

        return formation;
    }

    /// <summary>
    /// V1_4 NEW-04：把运行累计账里**本 Run 已形成批**的量并入 Stage 上下文的 `AlreadyCommittedQty`。
    /// 账为空 / 无账 / 无上下文 ⇒ 原样返回（零回归）。
    /// </summary>
    private static PiStageQuantityContext? MergeLedgerIntoStageContext(
        PiStageQuantityContext? stageContext,
        PiStageCommitLedger? ledger,
        string? productionInstructionNo,
        int materialId,
        string? targetStageCode)
    {
        if (stageContext is null || ledger is null) return stageContext;

        var already = ledger.Committed(
            productionInstructionNo ?? string.Empty, materialId, targetStageCode ?? string.Empty);

        return already == 0m
            ? stageContext
            : stageContext with { AlreadyCommittedQty = stageContext.AlreadyCommittedQty + already };
    }

    /// <summary>
    /// AUD-1-006 / B-010：C 桶「缺策略」时的**条件化保守兜底**评估。
    ///
    /// 【两条路径，2026-11-02 起】（旧版本把「有明确 PI」当总前提，无 PI 直接回落硬未排 —— 已按 v1.15 §1320 纠正）：
    ///   · **有 PI**（`ProductionInstructionNo` 非空）⇒ 走 B-010 条件化兜底，前置三条**同时**成立才适用：
    ///   ① **唯一明确真实 MTS PI 来源** —— `demand.ProductionInstructionNo` 非空；
    ///   ② **Policy 完全无匹配** —— 由调用点保证（仅 `IsMissingPolicy` 进入）；
    ///   ③ **Stage 合法自由量可靠** —— 需 PI 权威剩余量（`PiRemainingFact.PiRemainingQty`，
    ///      `Core/Dto/PiRemainingFact.cs`：`max(PiQuantity − ReceivedQty, 0)`）与 Stage 自由余额。
    ///
    /// 适用 ⇒ 按 `Q_C = demand.NetOutputQty` 组织**一个** Stage 执行批候选：
    ///   · **不伪造**物料级 Min/Max/Preferred（B-010）；
    ///   · **不额外优化拆合**（B-010）；
    ///   · `Q` **不得扩大、不得静默截断**（B-010）—— 超出 PI 合法可用量必须**显式记录未满足**。
    ///
    /// ⚠ 本 Run 的 ③ **无载体**：`PiRemainingFact` 已存在于 Core，但**未投影进 `DomainSolveRequest`**
    ///   （全仓 grep：`LPS.APS.Scheduling` 零命中；AUD-1-D04 归 2号位 装载）
    ///   ⇒ 1号位 **无法验证**「Stage 合法自由量可靠」这一前置 ⇒ **不得凭空造批**
    ///   （遵 [[lps-no-lowering-targets-redline]]：做不到直说，不把「替代路径」当达标）
    ///   · **无 PI**（`ProductionInstructionNo` 为空）⇒ 走 v1.15 §1320「合法无 PI 来源」软 Preferred：
    ///     按 `Q_C` 出**一个**执行批，**不进** PI 合法量门禁（§1319「无PI来源时不得猜造PI或借用PI数量公式」），
    ///     也不虚构 2/3 批候选（缺策略 ⇔ 无 Min/Max/Preferred ⇒ 拆批无经济依据，§1317）。
    ///
    ///   ⇒ （有 PI 且前置③不可评估时）返回 <see cref="ExecutionBatchFormation.PiQuantityContractPending"/>，把原因精确登记为
    ///     **契约待核**（而非笼统的 `BATCH_POLICY_MISSING`），并维持 Fail Closed。
    ///
    /// ── 2026-10-10 V1_3 F-02 整改（0号位 裁决 F-02）──
    ///   旧实现的两处缺陷已修：
    ///     · **取首条**：`foreach … break` 在多行匹配时**静默选定一条** ⇒ 改为**唯一性强制**（≥2 行即拒）；
    ///     · **以 `PiRemainingQty` 冒充 Stage 自由量**：旧实现只卡 `PiRemainingQty`，且注释把
    ///       「Stage 合法自由量」直接等同于 PI 剩余量 ⇒ 改为消费**独立的**
    ///       <see cref="PiStageQuantityContext.StageFreeEligibleQty"/>（**不得混用**），
    ///       并纳入 **PI Original** 与**同 PI 同 Stage 已占量**（B-009 完整四元量限）。
    ///   ⇒ 判定统一收敛到 <see cref="EvaluatePiLegalQuantityGate"/>（B-009 与 B-010 共用同一门禁）。
    ///
    /// 返回 `null` ⇒ **不适用**该兜底（仅「非正数量」一种）⇒ 调用方走原 `BATCH_POLICY_MISSING`。
    /// </summary>
    private static ExecutionBatchFormation? TryFormConservativePiBatch(
        LogicalProductionDemand demand,
        IReadOnlyList<PiRemainingFact>? piFacts,
        PiStageQuantityContext? piStageContext,
        PiStageCommitLedger? ledger)
    {
        // 非正数量不构成合法批（与 `DecideExecutionBatchPlan` 同口径），不适用兜底。
        // ── 0号位 v1.7（2026-11-19）：本兜底同样受「两类小数」约束 ──
        //   第二类（原生小数、非续作）的**执行批净量 = ceil(Q_raw)**；原始小数另记 `RawNetOutputQty`，
        //   供 Phase5 需求份额仍按 Q_raw 闭合。否则兜底批会产出 `13.2924` 这种小数执行批
        //   （FAMILY_CYL 离线重放实测：整数门禁直接打红整个 Domain）。
        decimal qc = demand.NetOutputQty;
        if (qc <= 0m)
        {
            return null;
        }
        if (!demand.IsContinuation && qc != decimal.Truncate(qc))
        {
            qc = decimal.Ceiling(qc);
        }
        // 投入侧按执行量等比缩放（允许小数，不整字段 Round）。
        var qcProc = demand.NetOutputQty > 0m
            ? demand.PlannedProcessQty * qc / demand.NetOutputQty
            : demand.PlannedProcessQty;

        // ── 2026-11-02｜**合法无 PI 来源**的完全缺配 C 桶（v1.15 §1320）──────────────────────────
        //   旧实现把「有明确 PI」当成本兜底的**总前提**，无 PI 直接 `return null` ⇒ 回落
        //   `BATCH_POLICY_MISSING` 硬未排。对照最新冻结文档，该前提**只对了一半**：
        //     ① v1.15 `:1319` 把「Stage 新增批**硬数量**」限定在「有真实且唯一 ERP PI 来源」的 C 桶，
        //        并逐字「无PI来源时不得猜造PI或**借用PI数量公式**」⇒ 无 PI **不进** PI 合法量门禁；
        //     ② v1.15 `:1320` 逐字「**完全缺配的合法C桶**（包含明确PI来源与**合法无PI来源**）…
        //        取 …`Q_C` 作为**仅本Run经济软Preferred建议**，进行有界合法候选评价」⇒ 软 Preferred
        //        **覆盖无 PI 情形**，不得因缺 PI 而落到硬未排；
        //     ③ v1.15 `:1311`（`MinExecutionBatchQty`/`Max`/`Preferred` 是**经济软参数**，
        //        「不得把软经济区间用作C桶硬失败」）——缺策略 ⇔ 三参数根本不存在 ⇒ 拆批候选**无依据**；
        //        按 `:1317`「只有一种合法选择时记录限制来源，不虚构候选」⇒ **只出 1 批 `Q_C`**，
        //        不虚构 2/3 批（拆批要有经济依据，无 Min/Max/Preferred 时不猜）。
        //     ④ `:1320` 末句「无真实PI的新规划任务不得直接MES下发」——本路径**只**在 Solver 内部
        //        形成执行批，**不产生、不改写任何 MES 下发资格**（下发资格由上游 `QuantityAuthority` 定，
        //        本处既不读也不写）。
        //   ⇒ 与 `QuantityAuthority = NONE`（`Core/Dto/LogicalProductionDemand.cs:363`「需求不带 PI 号」）
        //     口径一致：数量权威来自本 Run 的 `NetOutputQty`，与 PI 无关。
        if (string.IsNullOrWhiteSpace(demand.ProductionInstructionNo))
        {
            SolverDiagnostics.CountBatchSoftPreferredNoPi();
            return ExecutionBatchFormation.Legal(new[]
            {
                new ExecutionBatchDraft(
                    ExecutionBatchKey(demand.LogicalDemandKey, 1),
                    demand.LogicalDemandKey,
                    Ordinal: 1,
                    NetOutputQty: qc,
                    PlannedProcessQty: qcProc,
                    RawNetOutputQty: demand.NetOutputQty)
            });
        }

        // ── 2026-10-22：`ORDER_ONLY` 在**本条兜底路径**同样不适用 PI 法定量门禁 ──
        //   为什么必须补：本方法**直接**调 `EvaluatePiLegalQuantityGate`，不经过
        //   `ApplyPiLegalQuantityGate`。只改那边的话，同一需求会变成
        //   「有策略 ⇒ 放行、缺策略 ⇒ 被拦」—— 判定随策略库有没有配而变，不可解释（且缺策略那侧是硬失败）。
        //   ⇒ 与 `ApplyPiLegalQuantityGate` **同一判据、同一空事实集拒绝采信口径**，两处必须同步。
        //   ⚠ 本分支**不**登记 PI Stage 累计占用：本需求的数量不由该 PI 授权，
        //     占它的 Stage 自由量就是错记（会把其它真 PI 需求挤掉）。
        if (string.Equals(demand.QuantityAuthority, QuantityAuthorityValues.OrderOnly, StringComparison.Ordinal))
        {
            if (piFacts is null || piFacts.Count == 0)
            {
                // 事实集整体为空 ⇒ 不采信（否则整道硬门禁被静默关掉）⇒ 继续走下面的门禁，Fail Closed。
                SolverDiagnostics.CountPiLegalQuantityGateOrderOnlyRejectedEmptyFacts();
            }
            else
            {
                SolverDiagnostics.CountPiLegalQuantityGateSkippedOrderOnly();
                return ExecutionBatchFormation.Legal(new[]
                {
                    new ExecutionBatchDraft(
                        ExecutionBatchKey(demand.LogicalDemandKey, 1),
                        demand.LogicalDemandKey,
                        Ordinal: 1,
                        NetOutputQty: qc,
                        PlannedProcessQty: qcProc,
                        RawNetOutputQty: demand.NetOutputQty)
                });
            }
        }

        // V1_4 NEW-04：兜底路径同样消费**本 Run 已形成批**的累计占用。
        var effectiveStage = MergeLedgerIntoStageContext(
            piStageContext, ledger, demand.ProductionInstructionNo, demand.MaterialId, demand.StartStageCode);

        // 前置③：**唯一真实 MTS PI 来源 + Stage 合法自由量可靠** —— 收敛到 V1_3 统一门禁判定
        //   （唯一性 / Stage 位置可信 / 合法量 = min(PI Original, PI Remaining, StageFree − 同PI同Stage已占)）。
        //   B-010 兜底**不伪造** Min/Max/Preferred ⇒ `configuredMax: null`（不得把配置上限当兜底上限）。
        var reason = EvaluatePiLegalQuantityGate(
            qc, demand.ProductionInstructionNo, demand.MaterialId, demand.FactoryId, demand.StartStageCode,
            piFacts, effectiveStage, configuredMax: null);

        if (reason is not null)
        {
            // 2026-10-12：B-010 路径的拦截**必须单独计数** —— 既有 `PiLegalQuantityGateBlocked`
            //   只覆盖「有策略路径」（`ApplyPiLegalQuantityGate`），本条路径此前**一次都不计**。
            //   2号位 验收按计数器读「拦截」档 ⇒ 不补会把 233 条读成 0（见 1号位 致 2号位 答复件 §一）。
            SolverDiagnostics.CountPiLegalQuantityGateBlockedViaB010Fallback();
            return ExecutionBatchFormation.PiQuantityContractPending(
                "B010_PI_QUANTITY_CONTRACT_PENDING：C 桶需求在 Solver 输入中找不到有效 Batch Policy（BATCH_POLICY_MISSING），"
                + "且 B-010 条件化保守兜底所需的前置③「唯一真实 MTS PI 来源 + Stage 合法自由量可靠」未全部成立 —— "
                + reason);
        }

        // 2026-10-12：B-010 路径**真正成批**（= 放行档）同样单独计数（与上方拦截对称）。
        SolverDiagnostics.CountPiLegalQuantityGatePassedViaB010Fallback();

        // 过闸 ⇒ 登记本 Run 新增 Stage 批的累计占用（与正常路径同口径：一次批形成 = 至多一次登记）。
        if (ledger is not null && !string.IsNullOrWhiteSpace(demand.StartStageCode))
        {
            // v1.9 H2：与正常路径同口径带上需求身份（B-010 兜底批同样要能被精确撤销）。
            ledger.Commit(demand.ProductionInstructionNo!, demand.MaterialId, demand.StartStageCode, qc,
                demand.LogicalDemandKey);
        }

        // 适用 ⇒ **一个** Stage 执行批候选（Q_C 原值，不伪造 Min/Max/Preferred、不额外优化拆合）。
        return ExecutionBatchFormation.Legal(new[]
        {
            new ExecutionBatchDraft(
                ExecutionBatchKey(demand.LogicalDemandKey, 1),
                demand.LogicalDemandKey,
                Ordinal: 1,
                NetOutputQty: qc,
                PlannedProcessQty: qcProc,
                RawNetOutputQty: demand.NetOutputQty)
        });
    }

    /// <summary>
    /// 按**给定批数**切分并（可选）复核合法域 —— <see cref="FormExecutionBatches"/>（V1 基线，nMin）
    ///   与 P1-01 优化候选共用同一段切分逻辑（逐分不丢 + 边界复核），保证两条路径切分口径一致。
    ///
    /// 切分后逐批复核合法域：**仅在策略真正驱动了拆批**时校验（四舍五入可能把边界批推出域 ⇒ 越域即冲突，不静默放行）。
    ///   排除「批数由更高优先级规则定死」的情形 —— 此时批数量**不受策略 Min/Max 管辖**，
    ///   据策略判其越界会把合法批误杀：
    ///     · A/B（`IsContinuation` / `NoSplitMerge`）⇒ 恒 1 批（B-003：A/B 不做普通自由拆合批）。
    ///   （P0-01 后「缺策略」已不再进入本方法：C 桶缺策略在 `DecideExecutionBatchPlan` 即判硬失败。）
    /// </summary>
    private static ExecutionBatchFormation BuildBatchFormation(
        LogicalProductionDemand demand,
        BatchPolicyRuleSnapshot? policy,
        int count)
    {
        var batches = new List<ExecutionBatchDraft>(count);
        decimal netAssigned = 0m;
        decimal rawAssigned = 0m;
        decimal procAssigned = 0m;

        for (int ordinal = 1; ordinal <= count; ordinal++)
        {
            bool last = ordinal == count;

            decimal batchNet;
            decimal rawBatchNet;
            if (!demand.IsContinuation
                && demand.NetOutputQty > 0m
                && demand.NetOutputQty == decimal.Truncate(demand.NetOutputQty))
            {
                // ── 0号位 v1.2 §二.3/§二.4（2026-11-19 落地）：**新增可执行批净量必须整数** ──
                //   非续作（A/B 豁免）且需求净量为整数的，按「整除 + 余数逐批 +1」切分：
                //     5 拆 2 批 ⇒ 2 + 3；13 拆 3 批 ⇒ 4 + 4 + 5；**绝不**产出 X.5 / 13.3333 这类小数批。
                //   `PlannedProcessQty`（投入侧，含良率放大）仍按原算法可小数 —— 冻结明写投入侧允许小数。
                var total = decimal.Truncate(demand.NetOutputQty);
                var baseNet = decimal.Floor(total / count);
                var remainder = total - baseNet * count;          // 0..count-1，整数
                batchNet = baseNet + (ordinal <= remainder ? 1m : 0m);
                rawBatchNet = batchNet;                           // 第一类：原始量本就是整数
            }
            else if (!demand.IsContinuation && demand.NetOutputQty > 0m)
            {
                // ── 0号位 v1.7（2026-11-19）：**第二类（原生小数）先圆整一次、再拆批** ──
                //   逐字口径：「V1 按本次新成批原始需求净量是否为整数区分；原始为正且含小数 ⇒
                //   先对本次实际成批的原始合计净量做一次向上圆整；不得在合批前逐需求圆整，
                //   也不得在合批后逐子批分别圆整」＋「逐批净生产量 b_i 为正整数，且 Σb_i = Q_exec」。
                //   实现：Q_target = ceil(NetOutputQty)，再按「整除 + 余数逐批 +1」分配到本需求各批
                //   ⇒ 14.754 拆 3 批 = 5+5+5（Σ=15，**不是** 3×ceil(4.918)=15 碰巧相等就要靠这一步保证）；
                //     14.754 拆 4 批 = 4+4+4+3（Σ=15，逐批各自 ceil 会得 16 —— 禁止）。
                //   `RawNetOutputQty` 保留本批**未圆整**的原始量（= Net/count 末批补余），供合批时按组一次 ceil。
                var target = decimal.Ceiling(demand.NetOutputQty);
                var baseNet = decimal.Floor(target / count);
                var remainder = target - baseNet * count;
                batchNet = baseNet + (ordinal <= remainder ? 1m : 0m);
                rawBatchNet = last
                    ? demand.NetOutputQty - rawAssigned
                    : decimal.Round(demand.NetOutputQty / count, 4, MidpointRounding.ToZero);
            }
            else
            {
                batchNet = last
                    ? demand.NetOutputQty - netAssigned
                    : decimal.Round(demand.NetOutputQty / count, 4, MidpointRounding.ToZero);
                rawBatchNet = batchNet;   // A/B 续作：冻结事实，原样（含 13.5 等历史小数）
            }

            decimal batchProc = last
                ? demand.PlannedProcessQty - procAssigned
                : decimal.Round(demand.PlannedProcessQty / count, 4, MidpointRounding.ToZero);

            // ── 0号位 v1.7 N-11（2026-11-19）＋ v1.1 §四 P0-01（2026-11-21）：**投入侧按本批实际执行量分配** ──
            //   「良率投入侧 `PlannedProcessQty` 按真实实际执行量及 Stage 规则计算，允许计算中的小数；
            //     MES 实际执行净量及每个新增批为正整数」「不得全字段 Round」。
            //   ⚠ 原实现只对**第二类（原生小数）**生效，**第一类（整数净量）仍均分** ⇒
            //     13 拆 4+4+5 时三批各拿 1/3 投料，**5 件批与 4 件批的投料、工时完全相同** ⇒
            //     5 件批资源分钟与实产量失配（0号位 v1.1 §四 P0-01 点名）。
            //   ⇒ 两类统一：按 `PlannedProcessQty × 本批执行量 ÷ Σ本批执行量` 分配；总量仍守恒。
            if (!demand.IsContinuation && demand.NetOutputQty > 0m)
            {
                // 分母 = 本轮**整数执行总量**：第一类 = NetOutputQty（本身即整数，与 ΣbatchNet 相等）；
                //   第二类 = ceil(NetOutputQty)（= Q_target，与上面 batchNet 的切分口径同源）。
                var target = demand.NetOutputQty == decimal.Truncate(demand.NetOutputQty)
                    ? decimal.Truncate(demand.NetOutputQty)
                    : decimal.Ceiling(demand.NetOutputQty);
                if (target > 0m)
                {
                    batchProc = last
                        ? demand.PlannedProcessQty - procAssigned
                        : decimal.Round(demand.PlannedProcessQty * batchNet / target, 4, MidpointRounding.ToZero);
                }
            }

            // ── BATCH-03（0号位 e31a6fb §3）：**批数量严格 > 0**，不得产出 0 件批 / 负尾差批 ──
            //   均分 + 末批补余量在「批数 > 可分辨数量」时会四舍五入出 0 批
            //   （如 Qty=0.0001 / 批数=3 ⇒ 前两批 `Round(…, 4, ToZero)` = 0）⇒ 直接判冲突，
            //   上层候选枚举会跳过该批数，而不是造出 0 件批。
            //   `PlannedProcessQty = 0`（纯 WAIT_ONLY 等）时允许加工量为 0，但净量仍必须 > 0。
            if (batchNet <= 0m || batchProc < 0m || (batchProc <= 0m && demand.PlannedProcessQty > 0m))
            {
                return ExecutionBatchFormation.Conflict(
                    $"BATCH_QUANTITY_NOT_POSITIVE：批数={count} 时第 {ordinal} 批 净量={batchNet} / 加工量={batchProc} 不合法"
                    + "（不得产生 0 件批或负尾差批）");
            }

            netAssigned += batchNet;
            rawAssigned += rawBatchNet;
            procAssigned += batchProc;

            batches.Add(new ExecutionBatchDraft(
                ExecutionBatchKey(demand.LogicalDemandKey, ordinal),
                demand.LogicalDemandKey,
                ordinal,
                batchNet,
                batchProc,
                rawBatchNet));
        }

        // ── R-1（2026-10-12，B-011 / 03 §60 / 07 §4651）：**删除**「切分后批数量越界 ⇒ Conflict」──
        //   经济 `Min/Max` 是**软优化输入**（03 §60 逐字：「不得把软经济区间用作 **C 桶硬失败**、物理容量或
        //   PI/Stage 数量上限」；07 §4651 逐字：「**不得再将「Qty 大于经济 Max」本身作为硬冲突条件**」）
        //   ⇒ 切分结果**不再**因越出经济区间而不合法；偏离量由 `CompareBatchPlans` 的**经济软层**（R-2）比较。
        //   ⚠ 真正的硬门禁（PI/Stage 合法量）**不在**本方法，而在 `FormExecutionBatches` 的
        //     `ApplyPiLegalQuantityGate`（B-009）—— 那才是必须 Fail Closed 的硬边界，本处不得重复也不得削弱。
        return ExecutionBatchFormation.Legal(batches);
    }

    /// <summary>
    /// 1号位 Solver **技术预算**（B-007 / AUD-1-005，0号位 2026-10-10《APS_V1_2_20261010.md》§3）。
    ///
    /// 为什么单列一个类型：这两个上限是 **Solver 有界搜索的技术预算**，**不是业务拆合批上限**
    ///   （B-007 逐字：「是 1号位 Solver 有界搜索技术预算，**不再按 Material+部门由车间维护**」；
    ///     「经验值 3/8 **不是统一业务上限**」）。它们**不得**再以业务 `BatchPolicyRuleSnapshot` 的
    ///   `MaxOptimizationSplitCount` / `MaxBatchCandidates` 列作为运行单一真相（v5.1.10 收口①：
    ///   该两列投影恒 null、**主链不得消费**，仅追溯）。
    ///
    /// 取源（按 B-007「有效值与运行版本应**单源可追溯**」）：
    ///   ① **正式参数版本载体（若存在）**：⑤ `SolverStrategyBlock.Split.MaxOptimizationSplitCount`
    ///      （`FrozenStrategySnapshot.cs` 清单 31；由 3号位 冻结、2号位 在 Run 冻结上下文装载）；
    ///   ② 无正式载体可用的那一项 ⇒ **1号位 有界、可追溯的版本化安全默认**（<see cref="VersionedSafeDefault"/>）。
    ///
    /// ⚠ `MaxBatchCandidates` **当前无正式参数版本载体**（`SplitParams` 只有 `MaxOptimizationSplitCount`；
    ///   `CandidateGuardrailBlock.SplitAlternatives` 语义为「拆分备选数」、已被 Phase4 消费，**不得挪用**）
    ///   ⇒ 走 ②，并登记为待 2/3号位 提供正式载体的契约项。
    /// ⚠ **硬 Max 强制拆出的基线批不受本预算限制**（B-007：「不能让预算限制硬 Max 强制拆批」）。
    /// </summary>
    public readonly record struct SolverBatchBudget(
        int MaxOptimizationSplitCount,
        int MaxBatchCandidates,
        string Source)
    {
        /// <summary>预算版本号（B-007：运行版本应单源可追溯）。</summary>
        public const string BudgetVersion = "SolverBatchBudget/v1";

        /// <summary>版本化安全默认 —— 优化性拆分批数上限（有界、可追溯；**非**业务上限）。</summary>
        public const int DefaultMaxOptimizationSplitCount = 3;

        /// <summary>版本化安全默认 —— 单问题最多评估候选数（含基线）。</summary>
        public const int DefaultMaxBatchCandidates = 8;

        /// <summary>无正式载体时的版本化安全默认（B-007 ②）。</summary>
        public static SolverBatchBudget VersionedSafeDefault { get; } = new(
            DefaultMaxOptimizationSplitCount,
            DefaultMaxBatchCandidates,
            $"{BudgetVersion}:default");

        /// <summary>来源自正式参数版本载体（⑤ `SolverStrategy.Split`）。</summary>
        public static SolverBatchBudget FromSplitParams(int maxOptimizationSplitCount) => new(
            maxOptimizationSplitCount < 0 ? DefaultMaxOptimizationSplitCount : maxOptimizationSplitCount,
            DefaultMaxBatchCandidates,
            $"{BudgetVersion}:SplitParams");
    }

    /// <summary>
    /// AUD-1-005：解析本 Run 的 <see cref="SolverBatchBudget"/>。
    ///   ① ⑤ `SolverStrategy.Split.MaxOptimizationSplitCount`（正式参数版本载体，若存在）⇒ 用之；
    ///   ② 否则 ⇒ <see cref="SolverBatchBudget.VersionedSafeDefault"/>。
    /// **绝不**读业务 `BatchPolicyRuleSnapshot` 的两列。
    /// </summary>
    internal static SolverBatchBudget ResolveSolverBatchBudget(DomainSolveRequest? request)
    {
        var split = request?.StrategySnapshot?.SolverStrategy?.Split;
        var budget = split is not null
            ? SolverBatchBudget.FromSplitParams(split.MaxOptimizationSplitCount)
            : SolverBatchBudget.VersionedSafeDefault;

        // ── V1_3 F-04：把**实际生效**的技术预算登记进 Run 快照（版本 / 取源 / 两个生效值）──
        //   0号位 裁决 F-04：「记录 Solver 有效技术预算的 Run 快照 / 追踪证据；检验输入变化、默认和
        //   业务旧列变化互不串联。」⇒ 本处是**唯一**解析点，写一次即代表本 Run 全量生效值。
        //   ⚠ 只登记本对象（纯 `SolverDiagnostics`，非契约 DTO）⇒ 不新增表、不改契约、不要求重新冻结业务。
        //   ⚠ 业务旧列（`BatchPolicyRuleSnapshot.MaxOptimizationSplitCount` / `MaxBatchCandidates`）
        //     **不在**本路径上 ⇒ 改动它们不会改变本快照（B-007 单源可追溯，见 F-04 反证测试）。
        // ── V1_4 NEW-06：**无条件**写进程级可检索快照（未开 `BeginScope()` 的生产 Run 也可追溯）──
        //   复审 NEW-06 判词（本号位核对：**成立**）：V1_3 只写 `SolverDiagnostics.Current`（`AsyncLocal`），
        //   而正常生产 Run（`SolveAsync` 未自动开 scope）**没有任何记录** ⇒ 预算诊断**不是**生产 Run 正式快照。
        //   ⇒ 除 scope 计数外，**始终**写带 Run 版本源三元组
        //     （`ScheduleRunId` / `StrategyProfileVersionId` / `ParameterSetVersionId`）的进程级快照。
        //   ⚠ 持久化落盘（`ScheduleRun` 表）仍归 2号位；1号位 交付的是**进程内可检索的正式快照**。
        SolverDiagnostics.RecordSolverBatchBudget(
            request?.ScheduleRunId,
            request?.StrategySnapshot?.StrategyProfileVersionId,
            request?.StrategySnapshot?.ParameterSetVersionId,
            SolverBatchBudget.BudgetVersion,
            budget.Source,
            budget.MaxOptimizationSplitCount,
            budget.MaxBatchCandidates);

        return budget;
    }

    /// <summary>
    /// P1-01（0号位 2026-10-07《未命名的Markdown文件 (7).md》§八）：**有界优化候选**批方案枚举。
    ///
    /// 候选（**结构上有界，≤5**，不新增任何默认值）：
    ///   · **首元素恒为 V1 基线**（`nMin` = 最小合法批数）—— 保证「无改善时基线胜出」，既有行为零回归；
    ///   · 合法**不拆**（1 批）；
    ///   · 合法 **2 批** / 合法 **3 批**；
    ///   · `PreferredBatchQty` **附近切分**（`nPref = round(Qty / PreferredBatchQty)`，越界即丢弃）。
    ///
    /// 两个上限**只收不放**，且**来源已按 AUD-1-005 整改**（0号位 2026-10-10《APS_V1_2_20261010.md》§3）：
    ///   · `MaxOptimizationSplitCount`：**仅限制优化性拆分**（批数 &gt; 基线者），不限制硬 Max 强制拆出的基线批数
    ///     （与 DTO 注释逐字一致：「不限制硬 Max 强制拆分」）；
    ///   · `MaxBatchCandidates`：单问题最多评估候选数（**含基线**）。
    ///   ⚠ 二者**一律来自入参 `budget`**（`SolverBatchBudget`），**不再从业务 `BatchPolicyRuleSnapshot` 读取**
    ///     —— 后者两列自 v5.1.10 收口① 起恒 null 且**主链不得消费**（B-007）。
    ///
    /// 每个优化候选都产出**合法**批（R-1：经济区间**不再**判不合法 ⇒ 无「越域丢弃」）；
    ///   ⚠ 候选**不**再按经济 `[Min, Max]` 过滤 —— 03 §60 逐字禁止「**只在候选生成层**消费」经济软信号。
    ///
    /// 不展开的条件（候选恒 = 1，直接返回基线）：
    ///   · A/B（`IsContinuation` / `NoSplitMerge`）/ 非正数量 / `!AllowSplit`
    ///     （`policy == null` 的 C 桶需求 P0-01 后已在上游判硬失败，到不了这里）；
    ///   · 唯一合法批数（`nMin == nMax`）。
    /// </summary>
    internal static List<ExecutionBatchFormation> EnumerateLegalBatchPlanCandidates(
        LogicalProductionDemand demand,
        BatchPolicyRuleSnapshot? policy,
        ExecutionBatchFormation baseline,
        SolverBatchBudget? budget = null)
        => EnumerateLegalBatchPlanCandidatesWithBudget(demand, policy, baseline, budget).Candidates;

    /// <summary>
    /// 与 <see cref="EnumerateLegalBatchPlanCandidates"/> 同一实现，额外回传**被技术预算挤掉的候选数**。
    /// <para>v1.31 I-07：预算只限制比较工作量；调用方在需求最终失败时据此标 `BudgetExhausted=true`，
    /// 但**不得**把预算停止当成业务无解。</para>
    /// </summary>
    internal static (List<ExecutionBatchFormation> Candidates, int OmittedByBudget)
        EnumerateLegalBatchPlanCandidatesWithBudget(
        LogicalProductionDemand demand,
        BatchPolicyRuleSnapshot? policy,
        ExecutionBatchFormation baseline,
        SolverBatchBudget? budget = null)
    {
        var list = new List<ExecutionBatchFormation> { baseline };

        if (policy is null || demand.IsContinuation || demand.NoSplitMerge
            || demand.NetOutputQty <= 0m || !policy.AllowSplit)
        {
            return (list, 0);
        }

        decimal qty = demand.NetOutputQty;
        decimal min = policy.MinExecutionBatchQty ?? 0m;
        decimal? max = policy.MaxExecutionBatchQty;

        // ── BATCH-01（0号位 2026-11-06《e31a6fb 拆批算法与 Phase2 优先整改指令》§3）──
        //   `ceil(Qty / 经济Max)` **不是**硬拆批依据，只是**经济参考批数**：
        //   冻结 §56 `:1329-1335` 把「不拆 / 2批 / 3批」列为代表性候选，经济 Max 不得成为
        //   「整批候选不得生成」的实质硬门。本变量只参与**挑选代表点与排序**，不参与任何合法性判定。
        int economicReferenceCount = max is decimal mx ? ClampToPositiveInt(Math.Ceiling(qty / mx)) : 1;

        int baselineCount = baseline.Batches.Count;

        var counts = new List<int>();
        bool TryAdd(int c)
        {
            if (c < 1 || c > MaxTechnicallyFormableBatches || counts.Contains(c))
            {
                return false;
            }
            counts.Add(c);
            return true;
        }

        // ── BATCH-02.1 / BATCH-02.3：`1` 批**无条件**进入候选 ──
        //   冻结要求「1 批至少要能作为**待真实试排**的可评价候选」；经济 Max 不再是门。
        //   ⚠ 选 1 批 ≠ 必须 Merge —— `AllowMerge` 与 `AllowSplit` 是两个独立资格，
        //     不得因为「旧多批合并身份载体不足」反过来屏蔽合法独立成批（BATCH-02.3 逐字）。
        //   ⚠ 2026-11-06 实测：「1 批无条件入候选」会让 11 个既有用例红，其中含「需求最终 0 条 Task」
        //     ⇒ 「1 批胜出但试排失败」没有回退路径（0号位 BATCH-02.5 的有限可行性扩展尚未实现）。
        //     ⇒ 本项**由开关控制、默认关闭**；开关打开后才把 1 批无条件加入候选。
        int nMaxEco = min > 0m ? ClampToPositiveInt(Math.Floor(qty / min)) : int.MaxValue;
        void TryAddInRange(int c)
        {
            if (c >= economicReferenceCount && c <= nMaxEco)
            {
                TryAdd(c);
            }
        }

        if (OneBatchCandidateEnabled)
        {
            if (TryAdd(1))
            {
                SolverDiagnostics.CountBatchOneBatchCandidate();
            }
        }
        else
        {
            TryAddInRange(1);
        }

        TryAddInRange(2);
        TryAddInRange(3);


        // `Preferred` 附近：仍只按正式发布值消费，不补默认 Preferred（BP-R3 末句）
        if (policy.PreferredBatchQty is decimal pref && pref > 0m)
        {
            TryAddInRange(ClampToPositiveInt(Math.Round(qty / pref, MidpointRounding.AwayFromZero)));
        }

        // 经济参考锚及其邻近（口径不变，只把 `nMin` 改名并去掉「合法性」含义）：
        //   04 BP-R3 逐字：「技术层**不得因 `{1,2,3,nPref}` 过滤造成零候选**」⇒ 补这两个点。
        //   ⚠ 不是伪造候选：两点都是真实合法批方案（R-1 后 `BuildBatchFormation` 恒合法）。
        TryAdd(economicReferenceCount);
        TryAdd(economicReferenceCount + 1);

        // ── 技术预算来源（AUD-1-005 整改）：**入参 `budget`**，绝不读业务 `policy` 的两列 ──
        //   `policy.MaxOptimizationSplitCount` / `policy.MaxBatchCandidates` 自 v5.1.10 收口①（2026-10-09 生效）
        //   起投影恒 null 且**主链不得消费**（B-007）。
        var solverBudget = budget ?? SolverBatchBudget.VersionedSafeDefault;

        // ── 预算名额不得被**基线自己**占掉（2026-11-07 实测修正）──
        //   基线（`baselineCount`）已经作为 `list[0]` 恒存在、循环里还会 `continue` 跳过，
        //   若它继续留在 `counts` 里参与预算截断，就等于**白吃一个优化名额**。
        //   开关关闭时碰巧无害（基线恰是最靠近经济参考的那个）；开关打开后
        //   `{1,3,4,6}` 取前 3 个 ⇒ 把「Preferred 附近」的 6 挤掉 ⇒ 经济软层根本没机会比较
        //   （实测：`BP_R2a` 由 6 批胜出变成 4 批胜出）。⇒ 截断前先剔除基线。
        counts.Remove(baselineCount);

        // ── BATCH-02.2：预算限制的是**比较工作量**，不是物理批数 ──
        //   旧写法：全部候选按「离 nMin 越近越优先」排序后截断 ⇒ `economicReferenceCount` 很大时
        //     「1 批」必被淘汰 = 经济 Max 变成事实上的候选排除机制（0号位 §1.3 指出的第二道门）。
        //   新口径：① 「1 批」**保底保留**；② 其余名额按「离经济参考近」填充；
        //          ③ 被挤掉的登记 `CandidateOmittedByBudget`，**不得**当成物理不合法。
        var ordered = counts
            .Where(c => c == 1)
            .Concat(counts.Where(c => c != 1)
                          .OrderBy(c => Math.Abs(c - economicReferenceCount))
                          .ThenBy(c => c))
            .ToList();

        // 上限①：`MaxOptimizationSplitCount` 限制**候选种数**，不按批数大小过滤
        //   上限②：`MaxBatchCandidates` 限制候选总数（基线恒保留 ⇒ 可容纳的优化候选 = cap - 1）
        int allowed = ordered.Count;
        if (solverBudget.MaxOptimizationSplitCount > 0)
        {
            allowed = Math.Min(allowed, solverBudget.MaxOptimizationSplitCount);
        }
        if (solverBudget.MaxBatchCandidates > 0)
        {
            allowed = Math.Min(allowed, Math.Max(0, solverBudget.MaxBatchCandidates - 1));
        }
        var omittedByBudget = 0;
        if (allowed < ordered.Count)
        {
            omittedByBudget = ordered.Count - allowed;
            SolverDiagnostics.CountBatchCandidateOmittedByBudget(omittedByBudget);
            ordered = ordered.Take(allowed).ToList();
        }

        foreach (var c in ordered)
        {
            if (c == baselineCount)
            {
                continue;
            }

            var formation = BuildBatchFormation(demand, policy, c);
            if (formation.IsLegal)
            {
                list.Add(formation);
            }
        }

        return (list, omittedByBudget);
    }

    /// <summary>
    /// **部分锁定剩余需求**克隆（拆自 <c>Schedule</c> 主循环内联体，2026-10-29）。
    ///
    /// 契约：**除两个数量外，其余字段全量逐字拷贝，不得漏项。**
    /// 历史教训（每次都是同一类错）：
    ///   · `RequiredStageCode`（PM《BOM取用…完整链路说明》§八）—— 漏拷 ⇒ 静默丢供给阈值语义；
    ///   · 路径身份 5 项（`ContinuationKey`/`RouteCode`/`PathId`/`NoSplitMerge`/`PreferredResourceCode`）
    ///     —— 漏拷 ⇒ A/B 固定路径退化为候选择优（违反 v1.6「A/B 固定 Route/Path」）；
    ///   · 需求身份 4 项（`IsRootDemand`/`BomNo`/`RequestDetailId`/`RepWorksetId`，2号位 r13743 J14-01/02/03）；
    ///   · **2026-10-29 实测漏项**：`DemandGoal`（冻结四层目标②「履约优先」的输入，读点
    ///     `PhaseTwoInitialScheduler.cs:3277/:3669`）与 `QuantityAuthority`（数量权威分级输入，
    ///     读点 `:5860/:6029`）—— 两个字段**早就存在**、**早就有人读**，却一直没被这个克隆带走。
    ///   · 2号位 2026-10-29 来件 §三 点名本处漏拷 `FactoryCode`（其 r13945 才把该载体落进
    ///     `LogicalProductionDemand`）；载体一进仓库即补齐，见下方 `FactoryCode` 赋值。
    ///   以上合起来说明一件事：**只挑「当前有人读」的字段抄是错的** —— 漏拷是静默错值，比编译错更难发现。
    ///   保真由 `DemandCloneFidelityTests` 按**反射逐字段**核（新增字段自动纳入，不用再人肉清点）。
    /// </summary>
    internal static LogicalProductionDemand CloneDemandForPartialLock(
        LogicalProductionDemand demand,
        decimal remainingNetOutputQty,
        decimal remainingPlannedProcessQty)
        => new()
        {
            LogicalDemandKey = demand.LogicalDemandKey,
            PlanVersionId = demand.PlanVersionId,
            DomainKey = demand.DomainKey,
            AllocationSequence = demand.AllocationSequence,
            DemandKey = demand.DemandKey,
            OrderId = demand.OrderId,
            MaterialId = demand.MaterialId,
            FactoryId = demand.FactoryId,
            FactoryCode = demand.FactoryCode,
            StartStageCode = demand.StartStageCode,
            StartOperationCode = demand.StartOperationCode,
            RequiredStageCode = demand.RequiredStageCode,
            NetOutputQty = remainingNetOutputQty,
            PlannedProcessQty = remainingPlannedProcessQty,
            RequiredAvailableTime = demand.RequiredAvailableTime,
            DemandSequence = demand.DemandSequence,
            ProductionInstructionNo = demand.ProductionInstructionNo,
            IsUnlocated = demand.IsUnlocated,
            UOM = demand.UOM,
            PreferredResourceId = demand.PreferredResourceId,
            FallbackResourceId = demand.FallbackResourceId,
            IsContinuation = demand.IsContinuation,
            ContinuationKey = demand.ContinuationKey,
            RouteCode = demand.RouteCode,
            PathId = demand.PathId,
            NoSplitMerge = demand.NoSplitMerge,
            PreferredResourceCode = demand.PreferredResourceCode,
            IsRootDemand = demand.IsRootDemand,
            BomNo = demand.BomNo,
            RequestDetailId = demand.RequestDetailId,
            RepWorksetId = demand.RepWorksetId,
            // 2026-10-29 补齐（此前两处克隆都漏）
            DemandGoal = demand.DemandGoal,
            QuantityAuthority = demand.QuantityAuthority
        };

    /// <summary>
    /// P0-01/P0-03：按执行批数量克隆需求（只改数量，其余字段**全量逐字拷贝**，不得漏项）。
    ///
    /// 只在 `batches.Count &gt; 1` 时调用；`count == 1` 一律直接用原 `LogicalProductionDemand` 实例
    /// （保证单批路径与旧版**逐字一致**，零回归）。
    /// </summary>
    /// <summary>
    /// 2026-12-04（Q11）：数量闸预留的提交/撤销。
    /// <para><paramref name="scale"/> = 0（零落定）⇒ **不写全局**，本次预留整体丢弃；
    /// 0&lt;scale&lt;1（部分落定）⇒ 只按**已落定比例**计入；scale=1 ⇒ 全额合并。
    /// 计算以「全局基线 + 本次增量 × 比例」为准，避免覆盖其它需求已提交的预留。</para>
    /// </summary>
    /// <summary>
    /// **共享供给台账下界**（0号位 v2.16 §3）：P2 主排程与 P4 同语义。
    /// <para>台账不可用（多边/不足）⇒ 不修改下界，由调用方沿用原 max(子件完工)+lag 并留痕。</para>
    /// </summary>
    /// <summary>
    /// 共享供给台账在本父件上的三种结局（0号位 v2.19 §2.2/§2.3）：
    /// <list type="bullet">
    ///   <item><see cref="Ok"/>：台账给出可证明下界；</item>
    ///   <item><see cref="OrderUnresolved"/>：顺序/身份歧义 ⇒ 只能保守延后并留痕；</item>
    ///   <item><see cref="SupplyUnreached"/>：按业务顺序累计必要量超过可证明供给 ⇒ **局部未闭合**，
    ///     不得回落「全量子件完工」或旧技术顺序放行。</item>
    /// </list>
    /// </summary>
    internal enum SharedSupplyFloorStatus
    {
        Ok = 0,
        OrderUnresolved = 1,
        SupplyUnreached = 2
    }

    internal static SharedSupplyFloorStatus TryApplySharedSupplyFloor(
        DomainSolveRequest request,
        IReadOnlyList<FinalTaskDraft> scheduledTasks,
        string demandKey,
        ConstraintContext constraints,
        Dictionary<string, decimal> pendingReservations,
        HashSet<string> fallbackReported,
        ref DateTime floor,
        decimal attemptQty = 0m,
        decimal parentNetOutputQty = 0m,
        IReadOnlyDictionary<string, decimal>? extraConsumedByChild = null,
        IReadOnlyDictionary<(string ChildKey, string SourceId), decimal>? extraConsumedBySource = null,
        // 2026-12-16（0号位 补丁说明「修首个错误提交点」）：本方案内**已落定批**的净量累计。
        //   用于把逐批必要量改为**累计差分**，消除各批独立除法的截断误差累积。
        //   默认 0 ⇒ 单批/首批与改前逐字相同。
        decimal attemptedQtyBefore = 0m)
        => TryApplySharedSupplyFloorCore(
            request, scheduledTasks, demandKey, constraints, pendingReservations, fallbackReported,
            ref floor, out _, attemptQty, parentNetOutputQty, extraConsumedByChild, extraConsumedBySource,
            attemptedQtyBefore);

    /// <summary>
    /// 同上，并带出**检查时选中的逐来源份额**（0号位 v2.23 §2.1）。
    /// 提交点提交这份明细，不得再按已消费总量 FIFO 重推来源。
    /// </summary>
    internal static SharedSupplyFloorStatus TryApplySharedSupplyFloor(
        DomainSolveRequest request,
        IReadOnlyList<FinalTaskDraft> scheduledTasks,
        string demandKey,
        ConstraintContext constraints,
        Dictionary<string, decimal> pendingReservations,
        HashSet<string> fallbackReported,
        ref DateTime floor,
        out Dictionary<(string ChildKey, string SourceId), decimal> reservationDetails,
        decimal attemptQty = 0m,
        decimal parentNetOutputQty = 0m,
        IReadOnlyDictionary<string, decimal>? extraConsumedByChild = null,
        IReadOnlyDictionary<(string ChildKey, string SourceId), decimal>? extraConsumedBySource = null,
        decimal attemptedQtyBefore = 0m)
        => TryApplySharedSupplyFloorCore(
            request, scheduledTasks, demandKey, constraints, pendingReservations, fallbackReported,
            ref floor, out reservationDetails, attemptQty, parentNetOutputQty, extraConsumedByChild, extraConsumedBySource,
            attemptedQtyBefore);

    private static SharedSupplyFloorStatus TryApplySharedSupplyFloorCore(
        DomainSolveRequest request,
        IReadOnlyList<FinalTaskDraft> scheduledTasks,
        string demandKey,
        ConstraintContext constraints,
        Dictionary<string, decimal> pendingReservations,
        HashSet<string> fallbackReported,
        ref DateTime floor,
        out Dictionary<(string ChildKey, string SourceId), decimal> reservationDetails,
        decimal attemptQty = 0m,
        decimal parentNetOutputQty = 0m,
        IReadOnlyDictionary<string, decimal>? extraConsumedByChild = null,
        // 0号位 v2.24 §2.1-1（2026-12-08）：**候选先落批的逐来源份额**。
        //   只加总量（v2.21 的 `extraConsumedByChild`）会让「总量含先批、来源账不含」
        //   ⇒ 逐来源分支必然对不上 ⇒ 第二批起被迫回落旧前缀（顺序错位的根源）。
        //   这里把逐来源也叠成**只读覆盖层**，全局账一动不动。
        IReadOnlyDictionary<(string ChildKey, string SourceId), decimal>? extraConsumedBySource = null,
        decimal attemptedQtyBefore = 0m)
    {
        reservationDetails = new Dictionary<(string ChildKey, string SourceId), decimal>();
        var edges = new List<(string ChildKey, decimal RequiredQty, decimal LagMinutes)>();
        foreach (var kv in constraints.CrossMaterialEdges)
        {
            if (!string.Equals(kv.Key.Parent, demandKey, StringComparison.Ordinal)) continue;

            if (constraints.CrossMaterialEdgeAmbiguous.Contains(kv.Key) || kv.Value.Count != 1)
            {
                ReportSharedSupplyFallback(constraints, demandKey, fallbackReported,
                    $"K06_EDGE_MULTI_UNRESOLVED({kv.Key.Child})");
                return SharedSupplyFloorStatus.OrderUnresolved;
            }

            var edge = kv.Value[0];
            if (edge.RequiredQty <= 0m) continue;
            edges.Add((edge.ChildKey, edge.RequiredQty, edge.LagMinutes));
        }
        if (edges.Count == 0) return SharedSupplyFloorStatus.Ok;

        // 前缀按**父件业务顺序**（DemandSequence），与 P4 同口径。
        var businessPrefixes = SharedSupplyLedger.TryComputeBusinessPrefixes(
            request, constraints, demandKey, edges.Select(e => e.ChildKey).ToArray());

        // 0号位 v2.20 §3.1：本父件在各子件上的**已提交量**（用于总量守恒闸；时间前缀仍按业务顺序）。
        //   0号位 v2.24 §2.1-1：**本候选已落定批的份额也要算进「本父件已提交」** ——
        //   否则第二批仍按「全边剩余量」判断，等于把先批吃掉的量又算一遍。
        var ownCommittedByChild = edges.ToDictionary(
            e => e.ChildKey,
            e => (constraints.SharedSupplyCommittedByEdge.TryGetValue((demandKey, e.ChildKey), out var committed) ? committed : 0m)
                 + (extraConsumedByChild is not null && extraConsumedByChild.TryGetValue(e.ChildKey, out var extraOwn) ? extraOwn : 0m),
            StringComparer.Ordinal);

        // v2.21 §3.1-3：逐批尝试时，本调用内已落定批的预留必须叠加进「已消费」视图，
        //   否则第二批会把第一批已经吃掉的份额再算一遍（部分落定会被放大）。
        IReadOnlyDictionary<string, decimal> consumedView = constraints.SharedSupplyConsumedQty;
        if (extraConsumedByChild is { Count: > 0 })
        {
            var merged = new Dictionary<string, decimal>(constraints.SharedSupplyConsumedQty, StringComparer.Ordinal);
            foreach (var kv in extraConsumedByChild)
            {
                merged[kv.Key] = merged.GetValueOrDefault(kv.Key) + kv.Value;
            }
            consumedView = merged;
        }

        // 0号位 v2.24 §2.1-1：逐来源同理。先落批的份额必须同时进**来源维度**的只读视图，
        //   否则「总量含先批、来源账不含」⇒ 逐来源分支必然对不上 ⇒ 第二批起被迫回落旧前缀，
        //   而那正是「用错位的账算早/算晚」的根源。全局四账一个字都不改。
        IReadOnlyDictionary<(string ChildKey, string SourceId), decimal> committedBySourceView =
            constraints.SharedSupplyConsumedBySource;
        if (extraConsumedBySource is { Count: > 0 })
        {
            var bySourceMerged = new Dictionary<(string ChildKey, string SourceId), decimal>(
                constraints.SharedSupplyConsumedBySource);
            foreach (var kv in extraConsumedBySource)
            {
                if (kv.Value == 0m) continue;
                bySourceMerged[kv.Key] = bySourceMerged.GetValueOrDefault(kv.Key) + kv.Value;
            }
            committedBySourceView = bySourceMerged;
        }

        // v2.21 §3.1-3：按**候选批实际必要量**（线性 BOM 折算）而不是全边剩余量求下界。
        Dictionary<string, decimal>? requestedQtyByChild = null;
        if (attemptQty > 0m)
        {
            requestedQtyByChild = new Dictionary<string, decimal>(StringComparer.Ordinal);
            foreach (var e in edges)
            {
                var own = ownCommittedByChild.TryGetValue(e.ChildKey, out var ownQty) ? ownQty : 0m;
                var remaining = Math.Max(0m, e.RequiredQty - own);
                // ── 2026-12-16（0号位 补丁说明「若账写入/回滚不符，修首个错误提交点」）──────────
                //   实测根因：本行原为 `RequiredQty * attemptQty / parentNetOutputQty`，**每批独立除法**。
                //   父件净量不能整除时（实测 201 = 3×67），各批 28 位截断误差**不互相补偿**，
                //   三批以上累加即偏离整值 ±1E-28（Run999622 失败边 24512→769699 实测
                //   available=1.9999999999999999999999999999、shortfall=1E-28）。
                //   修法：**累计差分**（望远镜求和）
                //     need_i = R×(前批累计+本批)/N − R×(前批累计)/N
                //   ⇒ Σ need_i ≡ R×(已落定总量)/N；全部落定时精确等于 R，消除累积残差。
                //   **不改容差、不放松校验、不删必要边**；部分落定时 Σ<R 的差额仍是真实未排，不补造。
                //   attemptedQtyBefore 默认 0 ⇒ 单批/首批与改前逐字相同。
                var need = parentNetOutputQty > 0m
                    ? e.RequiredQty * (attemptedQtyBefore + attemptQty) / parentNetOutputQty
                      - e.RequiredQty * attemptedQtyBefore / parentNetOutputQty
                    : Math.Min(remaining, attemptQty);
                requestedQtyByChild[e.ChildKey] = Math.Min(remaining, Math.Max(0m, need));
            }
        }

        if (!SharedSupplyLedger.TryComputeEdgeFloors(
                edges,
                // 0号位 v2.28 §一（甲）：P2 与 P5 必须同一判据 —— 必要 Stage 无工序时
                //   以「前段产出 + 适用 LT（WORK 推进）」作完成证据；缺 LT 不产事件（函数内判定）。
                // 2026-12-11（0号位 v1.5 A2-②）：把「试批内 > 子件共享供给时间线」单独计时（纯观测）。
                child =>
                {
                    long swTimeline = SolverDiagnostics.HotspotStart();
                    try
                    {
                        return SharedSupplyLedger.BuildTimelineForDemandIndexed(
                            request, scheduledTasks, child, constraints);
                    }
                    finally
                    {
                        SolverDiagnostics.HotspotEnd(swTimeline, SolverDiagnostics.Hotspot.P2SharedSupplyTimeline);
                    }
                },
                consumedView,
                out var quantityFloor,
                out var reservations,
                out var failures,
                out var reservationSlices,
                businessPrefixByChild: businessPrefixes,
                ownCommittedByChild: ownCommittedByChild,
                requestedQtyByChild: requestedQtyByChild,
                supplyFactKindForChild: child => SharedSupplyLedger.ClassifySupplyFacts(
                    request, scheduledTasks, child, constraints),
                committedBySource: committedBySourceView))
        {
            // 数量/供给不足 ⇒ **局部未闭合**，不得回落到「全量子件完工」把父件放行。
            var unreached = failures.Any(f => f.Contains("K06_SHARED_SUPPLY_UNREACHED", StringComparison.Ordinal));
            if (unreached)
            {
                constraints.TraceNotes.Add(new SolveTraceNote
                {
                    Key = demandKey,
                    ReasonCode = "K06_SHARED_SUPPLY_UNREACHED",
                    Level = "Info",
                    Message = "共享供给按业务顺序累计不足，局部未闭合（不回落全量完工）：" + string.Join("；", failures)
                });
                return SharedSupplyFloorStatus.SupplyUnreached;
            }

            // 顺序/身份歧义 ⇒ 允许保守延后（max 子件完工 + lag）并留痕，但绝不使用技术落定顺序。
            ReportSharedSupplyFallback(constraints, demandKey, fallbackReported, string.Join("；", failures));
            return SharedSupplyFloorStatus.OrderUnresolved;
        }

        var covered = new HashSet<string>(edges.Select(e => e.ChildKey), StringComparer.Ordinal);
        var allChildrenCovered = constraints.CrossMaterialParentToChildren.TryGetValue(demandKey, out var allChildren)
                                 && allChildren.All(c => covered.Contains(c));
        floor = allChildrenCovered
            ? quantityFloor
            : (quantityFloor > floor ? quantityFloor : floor);

        foreach (var reservation in reservations)
        {
            pendingReservations[reservation.Key] =
                (pendingReservations.TryGetValue(reservation.Key, out var existing) ? existing : 0m)
                + reservation.Value;
        }

        // 0号位 v2.23 §2.1：把本次检查选中的**逐来源份额**带出去 —— 提交点照此提交，禁止重推。
        foreach (var slice in reservationSlices)
        {
            var key = (slice.ChildKey, slice.SourceId);
            reservationDetails[key] = reservationDetails.GetValueOrDefault(key) + slice.Qty;
        }

        return SharedSupplyFloorStatus.Ok;
    }

    private static void ReportSharedSupplyFallback(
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

    internal static void CommitQuantityReservations(
        Dictionary<string, decimal> global,
        IReadOnlyDictionary<string, decimal>? local,
        decimal scale)
    {
        if (local is null || scale <= 0m) return;
        if (scale > 1m) scale = 1m;

        foreach (var reservation in local)
        {
            var baseline = global.TryGetValue(reservation.Key, out var existing) ? existing : 0m;
            var delta = reservation.Value - baseline;
            if (delta <= 0m) continue;
            global[reservation.Key] = baseline + delta * scale;
        }
    }

    /// <summary>
    /// 0号位 v1.7（2026-11-19）：**合批后的执行净量** —— 对合批组**原始合计向上圆整一次**。
    ///
    /// 逐字口径：「先合批、后对合批总量向上圆整一次」「不得在合批前逐需求圆整，也不得在合批后逐子批分别圆整」。
    ///   例 N-03：14.754 + 4.7666 = 19.5206 ⇒ **20**；
    ///   例 N-04：14.4 + 14.4 = 28.8 ⇒ **29**（逐需求各 `ceil` 会得 15+15=30 —— 明确禁止）。
    /// A/B（续作）不套本规则 ⇒ 原值相加（含 13.5 等历史小数，冻结事实不得改写）。
    /// </summary>
    internal static decimal MergeExecutionQuantity(
        decimal targetExecQuantity,
        decimal incomingExecQuantity,
        decimal rawTarget,
        decimal rawIncoming,
        bool roundingEligible)
        => roundingEligible
            ? decimal.Ceiling(rawTarget + rawIncoming)
            : targetExecQuantity + incomingExecQuantity;

    internal static LogicalProductionDemand CloneDemandWithBatchQty(
        LogicalProductionDemand demand,
        decimal netOutputQty,
        decimal plannedProcessQty)
        => new()
        {
            LogicalDemandKey = demand.LogicalDemandKey,
            PlanVersionId = demand.PlanVersionId,
            DomainKey = demand.DomainKey,
            AllocationSequence = demand.AllocationSequence,
            DemandKey = demand.DemandKey,
            OrderId = demand.OrderId,
            MaterialId = demand.MaterialId,
            FactoryId = demand.FactoryId,
            FactoryCode = demand.FactoryCode,
            StartStageCode = demand.StartStageCode,
            RequiredStageCode = demand.RequiredStageCode,
            StartOperationCode = demand.StartOperationCode,
            NetOutputQty = netOutputQty,
            PlannedProcessQty = plannedProcessQty,
            UOM = demand.UOM,
            RequiredAvailableTime = demand.RequiredAvailableTime,
            DemandSequence = demand.DemandSequence,
            ProductionInstructionNo = demand.ProductionInstructionNo,
            IsUnlocated = demand.IsUnlocated,
            PreferredResourceId = demand.PreferredResourceId,
            FallbackResourceId = demand.FallbackResourceId,
            IsContinuation = demand.IsContinuation,
            ContinuationKey = demand.ContinuationKey,
            RouteCode = demand.RouteCode,
            PathId = demand.PathId,
            NoSplitMerge = demand.NoSplitMerge,
            PreferredResourceCode = demand.PreferredResourceCode,
            // ── 2026-10-29 补齐（与 `CloneDemandForPartialLock` 同批；此前两处克隆都漏）──
            //   身份 4 项：`:770` 那处 2026-10-17 已补，本处**一直没补** ⇒ 拆批后的执行批静默丢需求身份。
            IsRootDemand = demand.IsRootDemand,
            BomNo = demand.BomNo,
            RequestDetailId = demand.RequestDetailId,
            RepWorksetId = demand.RepWorksetId,
            //   `DemandGoal`（冻结四层目标②「履约优先」输入）/ `QuantityAuthority`（数量权威分级输入）。
            //   `FactoryCode` 见上方与 `FactoryId` 同处赋值（2号位 r13945 新载体）。
            DemandGoal = demand.DemandGoal,
            QuantityAuthority = demand.QuantityAuthority
        };

    private FinalTaskDraft CreateTask(
        LogicalProductionDemand demand,
        OperationNode operation,
        int? resourceId,          // 非资源工序（UNCONSTRAINED/WAIT_ONLY）传 null → Task.ResourceId=NULL，不占资源（0号位 2026-09-22 裁决）
        DateTime start,
        DateTime end,
        decimal effectiveProcessMinutes,  // Duration-1：有效加工分钟（调用方已算好的 adjustedDuration，**本处不重算**）
        decimal setupMinutes,     // item1 接线（阶段二）：规则解析出的换型分钟（调用方经 FindSlotWithDynamicSetup/收敛迭代取得）
        ConstraintContext constraints,
        string? setupSource = null,  // SetupSource 填充（v1.2/5号位 值契约）：SetupOutcome → 大写 5 值
        string? batchDraftKey = null)   // P0-01/P0-02：本批归批键（null ⇒ 回落 ExecutionBatchKey(demandKey, 1)）
    {
        // P0-16修复：V1新生成的都是生产Task，统一使用PRODUCTION
        // UNLOCATED、无PI等作为独立标识/来源事实，不增加新TaskType
        string taskType = "PRODUCTION";

        // P0-04修复：补齐FinalTaskDraft必需字段，Duration已使用 StandardDuration × PlannedProcessQty ÷ CapacityFactor

        // AUD-1-002：执行批身份（跨 Stage 工序链）与 **Stage 执行批身份**（Stage 内 MES 批）分开 —— 见 StageExecutionBatchKey 注释。
        var executionBatchDraftKey = batchDraftKey ?? ExecutionBatchKey(demand.LogicalDemandKey);
        var producesStageBatchKey = ProducesStageExecutionBatchKey(demand);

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
            SetupTime = setupMinutes,   // item1 接线：规则值（原 operation.SetupTime 已废止，v1.2 §1.2）
            SetupSource = setupSource,  // SetupSource 填充：SetupOutcome → 大写 5 值（2号位 原样落库）
            Priority = demand.DemandSequence,
            IsVirtual = false,
            // v1.6 §新增/替换实施要求：FinalTask 必须原样回传 ContinuationKey + 回传真实 RouteCode/PathId。
            // ContinuationKey：1号位 **不生成、不解析**，从源 Demand 逐字拷贝（null 表示无该身份）。
            ContinuationKey = demand.ContinuationKey,
            // ExecutionBatchDraftKey：同一执行批下多 Operation 共 Key。
            // P0-02：键域为 (需求键, 批序号)，**不再由 Route/Path 派生**；批键由本批入参给定，缺省即 1 号批。
            ExecutionBatchDraftKey = executionBatchDraftKey,
            // AUD-1-002：Stage 内 MES 执行批身份（C 桶给值、A/B 留空）；**不是**上面那个跨 Stage 链键。
            //   T-003：MES 工单不跨 Stage ⇒ 跨 Stage 的三道工序必得**三个不同** Stage 键。
            StageExecutionBatchDraftKey = producesStageBatchKey
                ? StageExecutionBatchKey(executionBatchDraftKey, operation.StageCode)
                : null,
            StageExecutionBatchQty = producesStageBatchKey ? demand.NetOutputQty : null
        };
    }

    /// <summary>
    /// P1-08修复：资源编码回填（ResourceId → ResourceCode）。
    /// 查不到时返回空串，不抛异常（资源定义缺省时 FinalTaskDraft.ResourceCode 留空，2号位落库兜底）。
    /// resourceId 为 null（非资源工序 Task）时同样返回空串——非资源 Task 无资源编码。
    /// </summary>
    private static string GetResourceCode(int? resourceId, ConstraintContext constraints)
        => resourceId is int id && constraints.ResourceCodes.TryGetValue(id, out var code)
            ? code
            : string.Empty;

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
    /// 第4轮Merge修复：尝试合并到已有Task，或新排程
    /// 文档§十 10.3：不同Demand可以合并成一个FinalTask，只要Material/Operation/工艺相容、Resource能力允许、交期不被破坏、AllocationTaskShare完整保留
    /// </summary>
    private List<FinalTaskDraft> TryMergeOrSchedule(
        LogicalProductionDemand demand,
        List<OperationNode> operations,
        RoutingGraph routingGraph,
        string direction,
        ConstraintContext constraints,
        Dictionary<int, List<TimeWindow>> resourceOccupancy,
        List<FinalTaskDraft> scheduledTasks,
        Dictionary<string, List<(string DemandKey, decimal ShareQty)>> allocationTaskShare,
        Dictionary<string, LogicalProductionDemand> demandByKey,
        DateTime planningStart,
        DateTime planningEnd,
        DateTime dynamicMaterialFloor,
        StageOverlapParams stageOverlap,
        out FinalTaskDraft? mergedIntoTask,   // 2026-10-08 第②刀：真替换了既有 Task 时才非 null
        out List<FinalTaskDraft>? replacedTaskTable,   // 2026-10-27 四十一刀：单工序 Merge 真发生时的**新表**（未发生 ⇒ null）
        string? batchDraftKey = null,   // P0-01/P0-02：本批归批键（转交 ScheduleDemandOperations）
        bool requireIdentityPreservingMerge = false,   // P1-01：只合并到「未归属执行批」的目标 Task
        Dictionary<int, List<TimeWindow>>? occupancyPristine = null,   // 2026-10-08 COW：透传
        DomainSolveRequest? request = null,   // 2026-10-14：合批侧经济软偏离（R-2）解析 Batch Policy 所需
        Dictionary<string, List<FinalTaskDraft>>? batchGroupsIndex = null,   // 2026-10-19 性能：候选循环外预建的批分组索引（透传）
        CancellationToken cancellationToken = default)   // 2026-10-26 第十二刀：取消粒度下沉到**锚批**
    {
        // 四十一刀：默认「没有换表」。只有单工序 Merge **真替换了**一条时才在下方赋值。
        replacedTaskTable = null;

        // P0-07：连续份额不可被普通 Merge 破坏逐工单身份，直接独立排程，不尝试合并。
        // v1.6 `:26` + 0号位 2026-10-07 裁决 `:246`「`NoSplitMerge` 及固定 Route/Path 应**显式落实**」：
        //   A/B 语义含 `NoSplitMerge=true`（不拆不合）⇒ 此处显式读该冻结字段，
        //   不再只靠 `IsContinuation` 间接覆盖（两者当前同源，但契约字段须显式落实）。
        if (demand.IsContinuation || demand.NoSplitMerge)
        {
            mergedIntoTask = null;   // 连续份额不参与 Merge（P0-07）
            return ScheduleDemandOperations(
                demand, operations, routingGraph, direction, constraints,
                resourceOccupancy, planningStart, planningEnd, dynamicMaterialFloor, stageOverlap, batchDraftKey, occupancyPristine);
        }

        // ── OWN-P0-02（0号位 2026-10-10《APS_V1_1_20261010.md》§三）：**多 Operation Stage 执行批**合批 ──
        //   复审判词（本号位核对：**成立**）：
        //     · `FindMergeableTasks` 首行 `if (operations.Count != 1) return candidates;` ⇒
        //       「正常Stage多Operation工艺**无法参与完整合批**」；
        //     · 「先形成带 `ExecutionBatchDraftKey` 的 Task，再由 `requireIdentityPreserving` 拒绝已归批 Task
        //       ⇒ 当前常规多批 C 需求**缺真实合批路径**」。
        //   冻结模型（同文 §二.4）：C 桶可在合法条件下**合批**；「同一 Stage 执行批承载 N 个 Operation Task，
        //     多个需求份额各自可追溯」；「若 30 件+20 件合批方案胜出，形成**一个 50 件 Stage 执行批**
        //     及该 Path 上的 N 条 Operation 级 FinalTask…需求 A 的 30 件与 B 的 20 件由**份额账本**追溯」。
        //
        //   实现（= 复审核定的制造/APS 计算顺序「先形成合法候选组合 → 再联合择优 → 最后落定唯一 Stage 执行批身份」）：
        //     ① 找**已落定的完整 Stage 执行批**（同一批键、工序集合与候选 Path 完全一致、同物料/工厂/真实 Path/起点、
        //        未锁定、非 A/B 连续份额、且属**另一条需求**）—— 见 `FindMergeableStageBatches`；
        //     ② **先形成两个候选**：无合批目标 ⇒ 唯一候选 = 独立排程（**一次**运行，与整改前逐字一致）；
        //        有合批目标 ⇒ 「独立排 / 合并排」两候选各在隔离副本上试排；
        //     ③ **联合择优**（复审 §三 第 3 步「再对每个候选联合择优」）：按冻结四层目标
        //        （可行 → 履约 → 交期(受 Direction 控制) → Setup → **④.5 经济软偏离(R-2，2026-10-14 补齐)**）
        //        比较两候选，胜者在**真实上下文**上重跑落定；
        //        完全判平取独立排程 ⇒ 合批必须有可度量的改善才被采用（零回归）。见 `PreferStageMerge`。
        //     ④ 合批候选的做法 = **移出**目标批（Task / 资源占用窗 / 份额 / 产品时间线登记），
        //        再以**锚点需求身份 + 两需求数量之和**重跑 `ScheduleDemandOperations`（⇒ 产出该 Path 上**完整
        //        Operation 链**、同一批键、真实 RouteCode/PathId、真实 Calendar/Direction/Setup）；
        //     ⑤ 交期保护（P0-04 的多工序版）：合批不得把**任一**参与需求的交付推过其有效交期（M-02 反向用例）；
        //        失败 ⇒ 原样恢复目标批（不产生任何半成品状态）。
        //   ⚠ 目标必须是**另一条需求**（`LogicalDemandKey` 不同）：同需求的不同执行批是**拆批**的两半，
        //     把两半再合回会静默撤销拆批、并可能突破该需求 Batch Policy 的 Max ⇒ 不在本次开放范围（如实登记）。
        //   ⚠ 载体用**当前正式生效**的 `ExecutionBatchDraftKey`（1号位 生成、Phase4/Phase5 已消费）；
        //     **AUD-1-002 整改后**：`StageExecutionBatchDraftKey` **已由本号位产出**（`CreateTask` /
        //       `CreateNonResourceTask` / 本方法单工序 Merge 三处，C 桶给值、A/B 留空），
        //       与 `ExecutionBatchDraftKey` **不是同一字段** —— 前者 Stage 内 MES 批身份、后者跨 Stage 链身份。
        //       仍**不新建批次平台、不新增 Core 字段**（复用 2026-10-08 已存在的 Core 载体）。
        if (operations.Count > 1)
        {
            // 2026-10-20 十三刀：下标表已撤销 ⇒ 摘除段一律走 O(n) 全表扫描回落（原 `CountMergeStageNoIndex` 随之作废）。
            var stageBatches = FindMergeableStageBatches(
                demand, operations, scheduledTasks, constraints, demandByKey, batchGroupsIndex,
                requireIdentityPreservingMerge);
            // 2026-11-09 M2（0号位 v1.0 §2.2）：先按**全部已承接成员**做同 PI 核验并剔除跨 PI/混 PI 候选，
            //   再按「锚批交期不晚于当前需求且最接近 → 同交期批量小 → 稳定批键」排序。
            //   排序**只决定先试谁**，绝不执行真实排程、也不把晚交期当硬失败。LEGACY 不进入本段。
            var piAnchorRejected = P2FilterByPi
                ? PiStageAnchorPriority.FilterAndSort(
                    stageBatches, demand, constraints, demandByKey, allocationTaskShare,
                    applySorting: P2SortAnchors)
                : 0;

            // ── 无合法合批目标 ⇒ 唯一候选 = 独立排程（**一次**运行；与 OWN-P0-02 之前逐字一致）──
            //   这是常态路径：多工序 C 需求在开 Merge 时不因此多跑一次排程。
            if (stageBatches.Count == 0)
            {
                // ── 2026-11-07 W2（0号位 v3.0 §2.2）：区分两种「零锚点」 ──
                //   `NOT_ELIGIBLE`             = 业务上压根没有可合的另一个完整 Stage 批；
                //   `IDENTITY_UNREPRESENTABLE` = 锚点存在，但全部被**执行批身份守卫**挡掉
                //                                （单值 `ExecutionBatchDraftKey` 表达不出双身份 ⇒ 归 2号位）。
                //   两者对代码的结论完全不同，不得都写成「没有合法合批机会」。
                //   ⚠ 只有**开了诊断 scope** 才多做这一次重扫；生产路径（未开 scope）零额外开销。
                if (SolverDiagnostics.Active is not null)
                {
                    if (requireIdentityPreservingMerge)
                    {
                        var unscoped = FindMergeableStageBatches(
                            demand, operations, scheduledTasks, constraints, demandByKey,
                            batchGroupsIndex, requireIdentityPreserving: false);
                        if (unscoped.Count > 0) SolverDiagnostics.CountMergeIdentityUnrepresentable();
                        else SolverDiagnostics.CountMergeNotEligible();
                    }
                    else
                    {
                        SolverDiagnostics.CountMergeNotEligible();
                    }
                }

                mergedIntoTask = null;
                return ScheduleDemandOperations(
                    demand, operations, routingGraph, direction, constraints,
                    resourceOccupancy, planningStart, planningEnd, dynamicMaterialFloor, stageOverlap,
                    batchDraftKey, occupancyPristine);
            }

            // ── OWN-P0-02（复审 §三 第 2/3 步）：**先形成「独立排 / 合并排」两个候选，再联合择优** ──
            //   复审要求的顺序是「C桶先形成合法 Stage 合批/独立排程候选，再**联合比较**完整 Routing Path、
            //   Resource、Calendar、Direction、Setup、需求交付，选中后形成统一 Stage 执行批」。
            //   ⇒ 合批**不得**因为「合法就先拿下」而绕过择优：一个合法但更差的合批（更晚完成、且不多省 Setup）
            //     会在本层被独立排程淘汰。
            //   做法与 `SelectBestBatchPlan` 同口径：两个候选各在**隔离副本**上试排 → 按冻结四层目标比较 →
            //   胜者在**真实上下文**上重跑落定（排程确定性 ⇒ 与试排同结果）。试排的 TraceNotes 按水位回滚。
            var realTimeline = constraints.ProductTimeline;
            var traceNotesWatermark = constraints.TraceNotes.Count;

            // 候选 A：独立排程（与上方回落路径调用**逐字一致**的入参）。
            long swTimelineSep = SolverDiagnostics.HotspotStart();
            constraints.ProductTimeline = realTimeline.Clone();
            SolverDiagnostics.HotspotEnd(swTimelineSep, SolverDiagnostics.Hotspot.TimelineClone);
            var sepOccupancy = CloneOccupancy(resourceOccupancy, out var sepOccupancyPristine);
            // 2026-10-27 四十一刀：删除两行**死拷贝** —— `sepTasks` / `sepShares` 建完从未被读，
            //   且 `ScheduleDemandOperations` 根本不接收任务表/份额表（它只产新 Task）
            //   ⇒ 原来每次白拷 2.2 MB + 一份份额字典（`TryMergeStageBatch` 31,098 次 ≈ 68 GB 白搬）。
            //   候选 A 的隔离本来就只由 `sepOccupancy` + `ProductTimeline` 承担，删掉不影响任何判据。
            var separateProduced = ScheduleDemandOperations(
                demand, operations, routingGraph, direction, constraints,
                sepOccupancy, planningStart, planningEnd, dynamicMaterialFloor, stageOverlap,
                batchDraftKey, sepOccupancyPristine);
            var separateEnd = separateProduced.Count == 0
                ? DateTime.MinValue
                : separateProduced.Max(t => t.PlannedEndTime);
            var separateSetup = separateProduced.Sum(t => t.SetupTime);

            // ── R-2（2026-10-14 补齐；0号位《正式回复 v2.0》§二 S1-01 ④）：合批侧**经济软偏离** ──
            //   与拆批侧 `CompareBatchPlans` ④.5 **同口径**（同一助手 `EconomicDeviationForQty`）。
            //   数量口径：
            //     · 独立排程侧 = 本需求本批数量（`demand.NetOutputQty`）；
            //     · 合批侧     = 锚点批当前累计量 + 本需求本批数量（与 `TryMergeDemandIntoStageBatch` 的
            //                    `combinedNet` **逐字同源**，见该处注释）。
            //   ⚠ 只解析、不落定；缺 Valid 经济策略（含默认 Permissive 夹具）⇒ 两侧均 (0,0) ⇒ ④.5 恒平（零回归）。
            //   ⚠ **2026-10-14 修正（0号位《再次整改回执正式审核回复》§二 S1-01 第 4 条）**：比较口径必须是
            //     **两套完整合法候选方案的对应执行批集合**。旧实现独立侧只算 `dev(本需求量)`，**遗漏锚批原数量**
            //     `dev(锚量)` ⇒ 系统性偏向合批。
            //   ⚠ **2026-10-14 二次修正（0号位《致1号位综合正式审核回复 v1.1》§二.2）**：上一修只保证**单锚**
            //     完整；多锚时擂主存的是**绝对**偏离 ⇒ 跨锚点**标尺不一致**。现统一为**同一基线的增量**：
            //       · 基线          = 全部既有锚批保持原量 + 本需求独立成批 ⇒ 增量 `(0,0)`
            //       · 独立排程候选  = 基线本身                                    ⇒ 增量 `(0,0)`
            //       · 合批到锚点 i  = 仅锚批 i 改写 ⇒ `dev(锚量_i+本批) − dev(锚量_i) − dev(本批)`
            //     锚量逐锚点不同 ⇒ 合批增量在循环内按锚点计算（见 `SubEconomicDeviation`）。
            var economicPolicy = request is null
                ? null
                : ResolveExecutionBatchPolicy(demand, request, constraints).Policy;
            var separateDemandEconDev = EconomicDeviationForQty(demand.NetOutputQty, economicPolicy);

            // 候选 B：Stage 合批（在**同一初始上下文**的另一套隔离副本上）。
            // ── AUD-1-R01（0号位 2026-10-10《APS_V1_2_20261010.md》§4，RISK_UNVERIFIED）修复：**逐锚点试排** ──
            //   复审判词（本号位核对：**成立**）：旧实现只试 `stageBatches[0]`（`scheduledTasks` 中出现最早的
            //   那个合法合批目标）⇒ 存在**多个合法锚点**（或替代 Path 提供多个同形目标）时，可能漏掉业务更优方案。
            //   修法 = **每个合法锚点各形成一份合批候选**（一锚点一候选，**不枚举锚点组合** —— 与复审
            //   「不自动要求穷举全部组合」一致），全部候选与「独立排程」在**同一冻结四层目标**下逐个比较，
            //   取最优者落定。比较口径与 `SelectBestBatchPlan` / `PreferStageMerge` **同源**，不新增加权目标函数。
            //   每个候选都在**同一初始上下文**上试排：`ProductTimeline` 重新 `Clone()`、`TraceNotes` 回退到水位。
            var bestAnchorIndex = -1;                 // -1 = 独立排程胜出（= 该分支整改前的回落行为）
            FinalTaskDraft? bestMergeRepresentative = null;
            List<FinalTaskDraft>? bestMergeCombinedTasks = null;   // 2026-10-14（R-2）：擂主的合批后完整 Operation 链
            var bestMergeSetup = 0m;
            var bestMergeEconDev = (Range: 0m, Preferred: 0m);   // 2026-10-14：擂主的合批侧经济软偏离
            // 2026-10-14（R-2 / ④.6）：擂主的合批侧**资源效率增量**（除 Setup 外占用的增量，见循环内推导）。
            //   ⚠ 这是「**含人工槽**」口径的增量；`deviceScope != null` 时**不入比较**（只作对照留痕）。
            var bestMergeNonSetupIncrement = 0m;
            // ── R-2 设备口径**进入择优**（0号位 2026-10-16《第十三轮跨号位联合技术契约 v1.2 与 E1/E2/E3
            //   正式复核意见 v1.0》§5.1 ／处置矩阵 **J13-05**，判定 P1／合同内部冲突）──
            //   判词逐字：「仅提供一个可空 `DeviceResourceIds` 载体，**不能证明 1号位 评分器在正式 Run 接收
            //     非 NULL 纯设备集合并排除了人工槽**。……由 1号位 在**评分分支**使用该子集而非全量
            //     `AffectedResources`；……**不得默认让新正式 Run 一直走含人工路径**。」
            //   ⇒ ④.6 排序键**三态**：
            //     · `null`（未投影）⇒ **维持**含人工槽键（兼容边界，与改造前**逐字一致**，零回归）；
            //     · 非 `null` ⇒ 改取**纯设备键**（`ResourceEfficiencyEvaluator.DeviceScopeNonSetupOccupiedMinutes`）；
            //     · **空集 ≠ `null`** ⇒ 纯设备键恒 `0` ⇒ ④.6 判平（由 ⑤ Tie-breaker 接管），不回落成未投影。
            //   ⚠ 只收窄**评分子集**：`Resources` **仍完整保留**设备＋人工两类合法容量；人工槽**继续参与**
            //     资格与真实 Calendar；候选构造／可行性／履约判定**一律不动**。
            //   ⚠ 白名单集合**每个 Run 只建一次**（`BuildDeviceScopeSet`）⇒ 热路径**零额外分配**；
            //     `null` 时**完全不建集合**（连这一步都省掉）。
            var deviceScope = constraints.DeviceResourceIds is null
                ? null
                : ResourceEfficiencyEvaluator.BuildDeviceScopeSet(constraints.DeviceResourceIds);
            // 擂主的合批侧**纯设备**增量（仅 `deviceScope != null` 时被写入/读取）。
            var bestMergeNonSetupDeviceIncrement = 0m;
            // ── R2-C / §八.4（2026-10-15）：**等价合批锚点的稳定 Tie-breaker** ──
            //   擂主当前所在执行批的**锚批键**（`AnchorBatchKey`：`StageExecutionBatchDraftKey` →
            //   `ExecutionBatchDraftKey` → `FinalDraftId` 三级退取；前两级由
            //   `SEB|EB|{logicalDemandKey}|{ordinal:D3}|{stage}` / `EB|{logicalDemandKey}|{ordinal:D3}`
            //   派生 ⇒ **内容派生、与枚举次序无关**）。
            //   只用于「⑤ 完全判平时由谁接管擂主」的**稳定取舍**（判据集中在 `PreferChallengerOnTie`），
            //   **不参与**任何冻结层目标比较（`PreferStageMerge` 的入参逐字未变）。
            var bestAnchorBatchKey = string.Empty;
            // ── R2-C（0号位 2026-10-14《致1号位第五轮代码审核正式复核回复 v1.0》§三 R2-C）──
            //   留痕必须区分三件事：①「该指标存在差异」②「比较器到达 ④.6 层」③「④.6 实际决定采纳方案」。
            //   只有 ③ 才能用「increment／因效率择优」语义；② 判平才记 `NO_INCREMENT`；真实缺项才记 `DATA_MISSING`。
            //   ⇒ 逐锚点记录**比较器落点层**：
            //     · `bestDecidingLayer` = **擂主被采纳**时那次比较的落点层（合批被采纳才有意义）；
            //     · `lastReachedLayer` / `last*` = **最后一次擂台比较**的落点与**两侧事实**
            //       （全部锚点均被否决时，最终"独立排程胜出"由**最后一次**比较给出）。
            var bestDecidingLayer = FrozenLayer.None;
            var lastReachedLayer = FrozenLayer.None;
            List<FinalTaskDraft>? lastIncumbentCombinedTasks = null;   // 擂主侧 = 当时的擂主（合批锚）；null = 统一基线/未合批
            var lastIncumbentNonSetupIncrement = 0m;
            var lastChallengerAnchorIndex = -1;
            List<FinalTaskDraft>? lastChallengerCombinedTasks = null;
            var lastChallengerNonSetupIncrement = 0m;

            // ── **R2-C 多锚整改**（0号位 2026-10-14《致1号位第六轮代码审核正式复核意见 v1.0》§3.2 / §3.3，`RISK_UNVERIFIED`）──
            //   判词逐字：「追溯使用的 `traceIncrement` 是**合批锚点相对独立基线的增量**，而 `bestDecidingLayer`
            //     可能记录的是**新合批锚点B与上一位合批擂主A**的比较层。此时『④.6 让 B 胜过 A』和
            //     『B 相对独立方案节省多少』是**不同命题**」；「保存决定最终采纳的那次比较的**两个真实对手
            //     （含锚点身份和比较时的资源占用键）**、层身份与胜出方向；若另需展示『相对独立基线节时』，
            //     可在同一说明中作为**另一指标明确标注**，**不得把相对基线的描述冒充胜负原因**」。
            //   ⇒ 新增 `decisive*`：**决定最终采纳方案的那一次比较**（= 最后一次 `mergeWins == true`）的
            //     两侧真实对手（锚点序号 + 完整链 + 该侧的 ④.6 增量）。留痕的**胜负方向由两侧增量的差给出**
            //     （`decisiveChallengerIncrement − decisiveIncumbentIncrement`），**不再**用挑战者相对独立基线的符号。
            //   ⇒ 另记 `r2Reached*`：**本轮实际进行过的 ④.6 比较**（与「最终方案主决定层」并列的**第二事实**，
            //     §3.3 逐字：「最低限度区分『最终被选方案的主决定层』和『本轮实际进行过的④.6比较』两个事实」）。
            List<FinalTaskDraft>? decisiveIncumbentCombinedTasks = null;
            var decisiveIncumbentAnchorIndex = -1;
            var decisiveIncumbentNonSetupIncrement = 0m;
            var decisiveChallengerAnchorIndex = -1;
            List<FinalTaskDraft>? decisiveChallengerCombinedTasks = null;
            var decisiveChallengerNonSetupIncrement = 0m;
            var r2ReachedCount = 0;
            var r2LastIncumbentLabel = string.Empty;
            var r2LastChallengerLabel = string.Empty;
            // R2-C / §八.4：**决定最终采纳方案的那一次比较**是否由「⑤ 判平 Tie-breaker」接管。
            //   `true` ⇒ 留痕必须写明 Tie-breaker 且**不得**记「因资源效率择优」（判平 ≠ 效率决定）。
            var decisiveByTieBreak = false;

            // 2026-10-19 三次定位：登记**本次擂台的锚批数**（`stageBatches.Count`）。
            //   此前只有「TryMergeStageBatch 次数 / BatchPlanTrial 次数」这个**比值**（5.2 / 12.9 / 30.0），
            //   既不是真实均值、也没有最大值/分布 ⇒ 本行直接登记本体。纯观测。
            SolverDiagnostics.CountAnchorLoop(stageBatches.Count);
            // 2026-11-09 M3：候选总数与实际完整试排次数必须分开统计 —— 早停时两者不同。
            int anchorsTried = 0;
            bool firstFeasibleFound = false;

            // ── 2026-10-26 自报（纯观测）：本需求合批擂台的**墙钟**与其中**回滚占比** ──
            //   为什么加：PV190 现场 3 条需求吃掉 70% 墙钟，而对外只有 `Hotspot` 的**聚合秒数**，
            //   拿不到「是哪条需求、形状多大」⇒ 每轮都得靠人来回问。本自报让**下一次正式跑**
            //   自己在既有追溯通道里交口供（`SolveTraceNote`，2号位 的 `pv190.json` 直接可见）。
            //   ⚠ `ReasonCode` 用**决策说明层**取值（同 Setup 的 `ExplanationType` 先例），
            //     **不进**冻结 15 码字典、不改冻结值域；`Level=Warning` 只影响可读性。
            var swAnchorLoop = System.Diagnostics.Stopwatch.StartNew();
            var rollbackMsBefore = SolverDiagnostics.HotspotMsTotal(SolverDiagnostics.Hotspot.OccupancyRollback);

            // 2026-11-07 v5.0 §1.4.1：本需求**找到了真实锚点**（下面每个锚点都是一次真实重排）。
            if (stageBatches.Count > 0) SolverDiagnostics.CountMergeAnchorFound();

            for (var anchorIndex = 0; anchorIndex < stageBatches.Count; anchorIndex++)
            {
                // 2026-11-09（应 0号位 资料要求）：把锚批按「同 PI / 跨 PI / PI 缺失」分类。
                //   0=同 PI，1=跨 PI，2=取不到 PI（需求或锚批任一侧缺失）。纯观测，不参与任何判定。
                int mergePiClass = 2;
                var demandPiForStats = demand.ProductionInstructionNo;
                if (string.IsNullOrWhiteSpace(demandPiForStats))
                {
                    SolverDiagnostics.CountMergePiMissing(0);   // 当前需求自身没有 PI
                }
                else if (stageBatches[anchorIndex].Count == 0
                         || stageBatches[anchorIndex][0].SourceDraftId is not { } anchorSrcKeyForPi
                         || !demandByKey.TryGetValue(anchorSrcKeyForPi, out var anchorDemandForPi))
                {
                    SolverDiagnostics.CountMergePiMissing(1);   // 锚批代表需求查不到（不是"没填PI"）
                }
                else
                {
                    var anchorPiForStats = anchorDemandForPi.ProductionInstructionNo;
                    if (string.IsNullOrWhiteSpace(anchorPiForStats))
                    {
                        SolverDiagnostics.CountMergePiMissing(2);   // 锚批代表需求有键但 PI 为空
                    }
                    else
                    {
                        mergePiClass = string.Equals(anchorPiForStats, demandPiForStats, StringComparison.Ordinal) ? 0 : 1;
                    }
                }

                SolverDiagnostics.CountMergePi(mergePiClass, SolverDiagnostics.MergePiMetric.Anchor);
                long mergePiStartTs = System.Diagnostics.Stopwatch.GetTimestamp();
                // ── 2026-10-26 第十二刀：取消检查点下沉到**每个锚批** ──
                //   病：`Schedule` 的逐需求循环里只有 `:451` 一个检查点（无令牌时零开销，行为逐位不变），
                //    PV190 卡顿恰恰卡在**单条需求内部**的合批擂台 —— 624 秒里锚点循环一次都不回外层，
                //    `APS_RUN_TIMEOUT_MIN` 于是等于空转（实测 25 分钟超时到点也没停）。
                //   放这里而不是内层找槽循环：单次锚点 = 一次 `merge_scan`，实测 0.48 s
                //   （PV190 第三段卡顿 1,142 s ÷ 约 2,400 次 merge_scan）⇒ 取消延迟 ≲ 0.5 s，
                //   而内层是超热路径（9.22 亿次），加检查会实打实摊薄吞吐。
                //   抛出时机在**本锚点尚未改动任何表**之前 ⇒ 上一锚点的 `discardAfterRun` 已完成，
                //   不存在「半改」的占用表；且本类的 `BeginBatchGroupsOverlay` 覆盖层由 `finally` 回滚。
                cancellationToken.ThrowIfCancellationRequested();
                anchorsTried++;

                long swTimelineAnchor = SolverDiagnostics.HotspotStart();
                constraints.ProductTimeline = realTimeline.Clone();
                SolverDiagnostics.HotspotEnd(swTimelineAnchor, SolverDiagnostics.Hotspot.TimelineClone);
                if (constraints.TraceNotes.Count > traceNotesWatermark)
                {
                    constraints.TraceNotes.RemoveRange(
                        traceNotesWatermark, constraints.TraceNotes.Count - traceNotesWatermark);
                }

                // ── 2026-10-20 十七刀：占用表**不克隆**（`occupancyPristine = null` 关掉写时复制）──
                //   试排直接改**真表**，跑完由 `discardAfterRun` 按身份原样还原（与失败回滚同一套函数）。
                //   省下的是「为改而拷」：16k 实测 `DetachCopy` 6,362 ms = 12.9%（416,409 份 × 541 窗 ≈ 3.6 GB 分配）。
                var mrgOccupancy = resourceOccupancy;
                Dictionary<int, List<TimeWindow>>? mrgOccupancyPristine = null;
                // 2026-10-20 十七刀(续)：**任务表也不再拷贝** —— 本锚点 `detachTaskList:false`（不 RemoveAt）
                //   且 `discardAfterRun:true`（不 `AddRange` 落定），回滚的 `Insert` 只对 `index >= 0` 生效、
                //   而试排路径登记的索引恒为 `-1` ⇒ 传入真表也不会被写。
                //   省 `CloneTaskList`（16k 实测 44,914 次 × 22,296 引用 ≈ 8 GB 分配）。
                var mrgTasks = scheduledTasks;
                // ── 2026-10-20 十六刀：擂台**不再** `CloneShares(allocationTaskShare)` ──
                //   旧写法每个锚点克隆一份 18,468 条的字典（≈520 KB）× 891k 次 ≈ **480 GB 分配**（40k 实测），
                //   而这份克隆在锚点结尾**整份丢弃**（`:5509` 还原时间线；胜者事后按 `bestMergeCombinedTasks`
                //   重跑落定，从不读这份写入）⇒ 克隆纯属浪费。
                //   改为「就地写 + 撤销日志」：进入前记水位，锚点结束（无论成败）按水位**逆序**还原，
                //   真实表内容与「用克隆副本」逐字相同（证明见 `_shareUndo` 声明处）。
                var mrgShares = allocationTaskShare;
                var shareMark = BeginShareUndo(allocationTaskShare);
                long swMergeBatch = SolverDiagnostics.HotspotStart();
                FinalTaskDraft? anchorRepresentative;
                List<FinalTaskDraft> anchorCombinedTasks;
                SolverDiagnostics.CountMergeTrialStarted();
                SolverDiagnostics.CountMergePi(mergePiClass, SolverDiagnostics.MergePiMetric.Trial);
                // 2026-11-09 拆解 ②：量「合批试排内部」用掉多少拆批方案试排（未开画像时零开销）
                var profCounters = Phase2WindowProfiler.IsEnabled ? SolverDiagnostics.LiveCounters : null;
                var profBatchTrialBefore = profCounters is null
                    ? 0d
                    : profCounters.HotspotMs(SolverDiagnostics.Hotspot.BatchPlanTrial);
                try
                {
                    anchorRepresentative = TryMergeDemandIntoStageBatch(
                        demand, operations, routingGraph, direction, stageBatches[anchorIndex], constraints,
                        mrgOccupancy, mrgTasks, mrgShares, demandByKey,
                        planningStart, planningEnd, dynamicMaterialFloor, stageOverlap, mrgOccupancyPristine,
                        // 2026-10-19 性能：`mrgTasks` 是**丢弃副本**（`:4946` 建、`:4951` 传、此后零读取）⇒ 跳过列表摘除
                        //   （省 `DetachIndexBuild` 约 7% ΣPhase，业务结果不变，见 `TryMergeDemandIntoStageBatch` 注释）。
                        out anchorCombinedTasks, detachTaskList: false, discardAfterRun: true,
                        incomingBatchKey: batchDraftKey);
                }
                finally
                {
                    // 本锚点的份额写入一律**私有**：结束即还原（真实落定路径不在此天台内，见 `_shareUndo` 声明处）。
                    RollbackShareUndo(allocationTaskShare, shareMark);
                }

                SolverDiagnostics.HotspotEnd(swMergeBatch, SolverDiagnostics.Hotspot.TryMergeStageBatch);
                SolverDiagnostics.CountMergePi(
                    mergePiClass,
                    SolverDiagnostics.MergePiMetric.Ticks,
                    System.Diagnostics.Stopwatch.GetTimestamp() - mergePiStartTs);
                if (profCounters is not null)
                {
                    SolverDiagnostics.AddBatchTrialMsInMerge(
                        profCounters.HotspotMs(SolverDiagnostics.Hotspot.BatchPlanTrial) - profBatchTrialBefore);
                }
                // v5.0 §1.4.1：试排产不出任何 Task ⇒ 硬约束（日历/资源）拒绝，**不是**择优判负。
                if (anchorRepresentative is null)
                {
                    SolverDiagnostics.CountMergeHardRejectedCalendar();
                }
                else
                {
                    // A4：物理可行（试排产出了合法合批方案）—— 与"是否被采纳"是两个不同事实。
                    SolverDiagnostics.CountMergePhysicalFeasible();
                }
                var anchorSetup = anchorCombinedTasks.Sum(t => t.SetupTime);

                // 合批侧经济软偏离（2026-10-14 **二次修正**）：数量 = 锚点批累计量 + 本需求本批数量
                //   （与 `TryMergeDemandIntoStageBatch` 的 `combinedNet` 同源；批内数量一致 ⇒ 取 [0] 即可）。
                var anchorQty = stageBatches[anchorIndex][0].Quantity;
                //
                // ── 0号位 2026-10-14《APS V1｜致1号位综合正式审核回复 v1.1》§二.2 **判词核对：成立** ──
                //   判词逐字：「`r13685`的锚点循环在逐个比较时，当前擂主`bestMergeEconDev`只保存被合并锚点的
                //     新批偏离；当新锚点挑战成功时，新挑战者也只保存自身新批偏离，**其余没有合并的原有合法锚批
                //     没有被放到双方同一完整方案基准内**。因此M_13证明了'单锚完整'，不能证明'多锚全方案完整'。」
                //   旧实现确为**绝对**偏离 `dev(锚量+本批)`：跨锚点两两比较时**标尺不一致**（各锚点的既有批不同）。
                //   ⇒ 现统一到**同一基线**：「全部既有锚批保持原量 + 本需求独立成批」。
                //     · 独立排程候选 = 该基线**本身** ⇒ 增量恒 `(0,0)`（见下方 `incumbentEconDev`）；
                //     · 合批到第 i 个锚点 = 仅第 i 个锚批被改写 ⇒
                //       增量 = `dev(锚量_i + 本批) − dev(锚量_i) − dev(本批)`。
                //   两候选增量**同标尺** ⇒ 与「完整受影响执行批集合」口径等价：基线项
                //     `Σ_{j≠i} dev(锚量_j) + dev(本批)` 对全部候选相同，可约去。
                //   ⚠ **单锚时与旧实现逐字等价**（`dev(锚量+本批)` vs `dev(锚量)+dev(本批)`）⇒ 零回归。
                //   ⚠ 缺 Valid 经济策略 ⇒ 三项皆 `(0,0)` ⇒ 增量 `(0,0)` ⇒ 本层恒平（零回归，同旧注）。
                var anchorEconDev = SubEconomicDeviation(
                    EconomicDeviationForQty(anchorQty + demand.NetOutputQty, economicPolicy),
                    AddEconomicDeviation(
                        EconomicDeviationForQty(anchorQty, economicPolicy), separateDemandEconDev));

                // ── R-2 ④.6（**2026-10-14 新增**，0号位《APS V1｜致1号位综合正式审核回复 v1.1》§一.3.2）──
                //   与 ④.5 **同一「统一基线」手法**，避免跨锚点两两比较时标尺不一致：
                //     · 基线      = 全部既有锚批保持原量 + 本需求独立成批；
                //     · 独立排程候选 = 基线**本身** ⇒ 增量恒 `0`（见下方 `incumbentNonSetupIncrement`）；
                //     · 合批到锚点 i = **仅锚批 i 被改写** ⇒
                //       增量 = `占用(锚批_i + 本批) − 占用(锚批_i) − 占用(本批)`（**已扣 Setup**）。
                //   ⚠ 只算**除 Setup 外**的占用 ⇒ 与第 ④ 层（Setup 总量）**不重复计分**（§一.2.5）。
                //   ⚠ **不读日历、O(任务数)** ⇒ 可安全放在逐锚点热路径（可比窗口在落定后另算一次）。
                //   ⚠ 合批省下的是**真实产能占用**：增量为负 = 该合批释放了可利用产能 ⇒ 越小越优。
                // 2026-10-20 五次定位：④.6 资源效率评价段（含纯设备口径）耗时；纯观测。
                long swEffEval = SolverDiagnostics.HotspotStart();
                var anchorBatchOccupancy = ResourceEfficiencyEvaluator.Evaluate(stageBatches[anchorIndex]);
                var anchorCombinedOccupancy = ResourceEfficiencyEvaluator.Evaluate(anchorCombinedTasks);
                var separateDemandOccupancy = ResourceEfficiencyEvaluator.Evaluate(separateProduced);
                var anchorNonSetupIncrement =
                    anchorCombinedOccupancy.NonSetupOccupiedMinutes
                    - anchorBatchOccupancy.NonSetupOccupiedMinutes
                    - separateDemandOccupancy.NonSetupOccupiedMinutes;

                // R-2 设备口径增量（J13-05）：与上式**同构**（同一「统一基线」手法、同样扣 Setup），
                //   只是把三个占用换成**纯设备**口径。`deviceScope is null`（未投影）⇒ 恒 `0` ⇒ 下方取
                //   `anchorNonSetupIncrement`，热路径**零额外开销**（不建集合、不遍历）。
                var anchorNonSetupDeviceIncrement = deviceScope is null
                    ? 0m
                    : ResourceEfficiencyEvaluator.DeviceScopeNonSetupOccupiedMinutes(anchorCombinedTasks, deviceScope)
                      - ResourceEfficiencyEvaluator.DeviceScopeNonSetupOccupiedMinutes(stageBatches[anchorIndex], deviceScope)
                      - ResourceEfficiencyEvaluator.DeviceScopeNonSetupOccupiedMinutes(separateProduced, deviceScope);
                SolverDiagnostics.HotspotEnd(swEffEval, SolverDiagnostics.Hotspot.MergeEffEval);

                // **④.6 实际入比较的排序键**：已投影 ⇒ 纯设备键；未投影 ⇒ 含人工槽键（兼容边界）。
                var anchorNonSetupKey = deviceScope is null
                    ? anchorNonSetupIncrement
                    : anchorNonSetupDeviceIncrement;

                // 当前擂主：首轮 = 独立排程候选（相对统一基线的增量**恒为 (0,0)**，因为基线就是它本身）；
                //   其后 = 已胜出的合批候选（同一基线下的**增量**，与挑战者同标尺）。
                var incumbentFeasible = bestAnchorIndex >= 0
                    ? bestMergeRepresentative is not null
                    : separateProduced.Count > 0;
                var incumbentEnd = bestAnchorIndex >= 0
                    ? bestMergeRepresentative?.PlannedEndTime ?? DateTime.MinValue
                    : separateEnd;
                var incumbentSetup = bestAnchorIndex >= 0 ? bestMergeSetup : separateSetup;
                var incumbentEconDev = bestAnchorIndex >= 0
                    ? bestMergeEconDev
                    : (Range: 0m, Preferred: 0m);
                // 同一基线 ⇒ 独立排程候选的 ④.6 增量**恒为 0**（它就是基线本身）—— **两个口径都成立**。
                //   ⚠ 擂主侧与挑战者侧必须**同口径**（否则跨锚点比较标尺不一致）⇒ 与 `anchorNonSetupKey` 同一分支。
                var incumbentNonSetupIncrement = bestAnchorIndex >= 0
                    ? (deviceScope is null ? bestMergeNonSetupIncrement : bestMergeNonSetupDeviceIncrement)
                    : 0m;

                // R2-C：**本次比较的擂主侧身份**（合批锚点序号；-1 = 统一基线／未合批）与其完整链。
                //   擂主 = 当时的 `bestAnchorIndex`（可能是**上一位合批擂主 A**，也可能仍是统一基线）。
                //   ⇒ 留痕必须记录**这一对**，而不是事后用"挑战者相对独立基线"的符号代替。
                var incumbentAnchorIndexThisComparison = bestAnchorIndex;
                var incumbentCombinedTasksThisComparison = bestMergeCombinedTasks;

                var (mergeLayer, mergeWins) = PreferStageMerge(
                        separateFeasible: incumbentFeasible,
                        separateEnd: incumbentEnd,
                        separateSetup: incumbentSetup,
                        separateEconDev: incumbentEconDev,
                        mergeFeasible: anchorRepresentative is not null,
                        mergeEnd: anchorRepresentative?.PlannedEndTime ?? DateTime.MinValue,
                        mergeSetup: anchorSetup,
                        mergeEconDev: anchorEconDev,
                        demand, constraints, direction,
                        separateNonSetupOccupiedMinutes: incumbentNonSetupIncrement,
                        mergeNonSetupOccupiedMinutes: anchorNonSetupKey);

                // ── R2-C / §八.4（2026-10-15）：**等价合批锚点的稳定 Tie-breaker** ──
                //   `PreferStageMerge` 判「挑战者未胜」且落点**仍是 ④.6** ⇒ 两侧在 ①～④.5 全平、④.6 也**判平**
                //   （两侧增量相等）或 ④.6 输入缺项。此时若直接「维持擂主」，则**完全判平**的胜者 =
                //   **先被枚举**的那个锚点；而枚举次序来自 `FindMergeableStageBatches` 的 `groups.Values`
                //   （`scheduledTasks` 插入次序 —— Phase4 局部修复会在表尾追加 Task ⇒ 该次序**可漂移**）。
                //   这是**偶然次序**，不是业务优先级 ⇒ 违反 §八.4「不因普通枚举顺序漂移」。
                //   ⇒ 完全判平改由**锚批键字典序最小者**胜出（内容派生 ⇒ 次序无关）。判据集中在
                //     `PreferChallengerOnTie`（**纯函数**，可被单测直接反证）。
                //   ⚠ 擂主**仍为统一基线**时**不**接管 ⇒ 「合批 vs 独立排程判平取独立排程」这一
                //     「合批须有可度量改善才被采用」的零回归原则**逐字不变**（该规则本身已次序无关：
                //     任一锚点判平即不采纳 ⇒ 全部锚点判平 ⇒ 恒取基线，与枚举次序无关）。
                //   ⚠ 接管**不改变层身份**（仍为 ④.6）⇒ 留痕仍走 (甲)，但结论由两侧增量之差（= 0）
                //     给出 ⇒ `TraceNoIncrement`（「指标相同／无增量差异」）⇒ **不得**误报「因资源效率择优」。
                var anchorBatchKey = AnchorBatchKey(stageBatches, anchorIndex);
                var winsByTieBreak = PreferChallengerOnTie(
                    mergeWins, mergeLayer, anchorRepresentative is not null,
                    bestAnchorIndex, anchorBatchKey, bestAnchorBatchKey);
                if (winsByTieBreak)
                {
                    mergeWins = true;
                }

                // R2-C：登记**本次**比较的落点与**两侧**事实（不论胜负）。
                lastReachedLayer = mergeLayer;
                lastIncumbentCombinedTasks = incumbentCombinedTasksThisComparison;
                lastIncumbentNonSetupIncrement = incumbentNonSetupIncrement;
                lastChallengerAnchorIndex = anchorIndex;
                lastChallengerCombinedTasks = anchorCombinedTasks;
                lastChallengerNonSetupIncrement = anchorNonSetupKey;

                // R2-C **第二事实**（§3.3）：本轮**真正到达 ④.6** 的比较次数 + 最后一次的对手身份。
                //   「本轮实际进行过的 ④.6 比较」与「最终采纳方案的主决定层」是**两个不同事实**，
                //   不得用后者的沉默推断前者未生效（§3.3 逐字）。
                if (mergeLayer == FrozenLayer.ResourceEfficiency)
                {
                    r2ReachedCount++;
                    r2LastIncumbentLabel = AnchorIdentityLabel(stageBatches, incumbentAnchorIndexThisComparison);
                    r2LastChallengerLabel = AnchorIdentityLabel(stageBatches, anchorIndex);
                }

                if (mergeWins)
                {
                    bestAnchorIndex = anchorIndex;
                    SolverDiagnostics.CountMergePi(mergePiClass, SolverDiagnostics.MergePiMetric.Adopted);
                    // A4：本次比较胜出（≠ 最终采纳：后续锚点仍可能改写擂主，尽管甲方案下首可行即停）。
                    SolverDiagnostics.CountMergeComparedWins();
                    bestMergeRepresentative = anchorRepresentative;
                    bestMergeCombinedTasks = anchorCombinedTasks;
                    bestMergeSetup = anchorSetup;
                    bestMergeEconDev = anchorEconDev;
                    bestMergeNonSetupIncrement = anchorNonSetupIncrement;
                    bestMergeNonSetupDeviceIncrement = anchorNonSetupDeviceIncrement;
                    bestAnchorBatchKey = anchorBatchKey;
                    bestDecidingLayer = mergeLayer;

                    // R2-C：**决定最终采纳方案**的那一次比较 —— 保存**两个真实对手**（§3.2 最小整改）。
                    //   ⚠ 每次 `mergeWins` 覆盖 ⇒ 循环后留下的是**最后一次胜负比较**（采纳方案的最后一次改写）。
                    decisiveIncumbentAnchorIndex = incumbentAnchorIndexThisComparison;
                    decisiveIncumbentCombinedTasks = incumbentCombinedTasksThisComparison;
                    decisiveIncumbentNonSetupIncrement = incumbentNonSetupIncrement;
                    decisiveChallengerAnchorIndex = anchorIndex;
                    decisiveChallengerCombinedTasks = anchorCombinedTasks;
                    decisiveChallengerNonSetupIncrement = anchorNonSetupKey;
                    decisiveByTieBreak = winsByTieBreak;
                }
                else if (anchorRepresentative is not null)
                {
                    // v5.0 §1.4.1：合批方案**合法产出了**，只是在冻结层序比较中落败 ⇒
                    //   与「硬拒绝」「没找到锚点」是三种不同结论，不得混记。
                    SolverDiagnostics.CountMergeComparedRejected();
                }

                // 2026-11-09 M4（0号位 v1.0 §2.3）：**第一条真实物理可行锚批**已完成与独立基线的既有比较。
                //   它最终是否采纳，由上方 `PreferStageMerge` 层序决定；**不得**继续试第二条可行锚批。
                //   ⚠ 判据是 `anchorRepresentative is not null`（真实试排返回非 null），
                //      **不是** `mergeWins`（那是"是否采纳合批"，两个不同问题）。
                // ── 2026-11-09 P0 修正（0号位《BOM并行期 Phase2 安全性能优化 v1.0》§1 表 / §6.1）──
                //   旧判据 `anchorRepresentative is not null` 只表示"物理可行"，**不能**作为停止条件：
                //   首锚物理可行但输给独立方案时，第二锚仍可能被采纳 ⇒ 直接 break 会漏掉。
                //   现改为：**只有"真实可行且按原比较胜过独立基线"（`mergeWins`）才停止**；
                //   物理可行但比较落败 ⇒ 继续下一个锚批。
                //   ⚠ 本修正覆盖 2026-11-09 前件 v1.0 §2.3 / §3-M4 的相反表述，以后到的本件为准。
                // 2026-11-10（0号位《审核与下一轮指令 v1.0》§0.2 / §2）：**恢复甲方案** ——
                //   首个通过完整硬约束的物理可行锚批，完成与独立排程的既有比较后**立即停止**；
                //   **即使比较输给独立方案也停止**（`mergeWins` 只决定是否采纳合批，不决定是否继续找锚批）。
                //   ⚠ 2026-11-09 优化指导 §6.1、2026-11-10 前件 §3-B4 中"必须 mergeWins 才停"的表述**已被撤销**。
                if (P2StopAtFirstFeasible && anchorRepresentative is not null)
                {
                    firstFeasibleFound = true;
                    break;
                }
            }

            // 试排回滚：还原真实时间线 + 按水位清掉**全部**试排的 Setup 追踪（落定重跑会重写恰好一份）。
            constraints.ProductTimeline = realTimeline;
            if (constraints.TraceNotes.Count > traceNotesWatermark)
            {
                constraints.TraceNotes.RemoveRange(
                    traceNotesWatermark, constraints.TraceNotes.Count - traceNotesWatermark);
            }

            // ── R-2 ④.6 留痕（0号位 §一.3.4：指标相同时须显式记录「指标相同／无增量差异」；缺项须记真实缺项、
            //    **不得编造比率**；R2-C：**不得**由「差额非零」冒充「本层决定了胜负」）──
            //   【**R2-C 多锚整改**后的留痕结构（第六轮 §3.2/§3.3）】
            //     (甲) **决定层 = ④.6** ⇒ 写一条「**决定最终采纳方案的那一次比较**」：
            //          两侧对手 = `decisive*`（擂主侧锚点身份 + 挑战者侧锚点身份 + 各自 ④.6 增量），
            //          胜负方向由 **两侧增量之差** 给出（`VerdictFromMergeIncrement(差值)`）——
            //          **不再**用「挑战者相对独立基线的增量」冒充「B 相对 A」的胜负原因（§3.2 判词逐字）；
            //          相对独立基线的增量在同一说明中**另标签出**（`另计（非本条胜负依据）`）。
            //     (乙) **决定层 ≠ ④.6 但本轮有比较到达 ④.6** ⇒ 写一条「④.6 被执行但**未**决定采纳方案」
            //          （与 (甲) 互斥）：避免由「最终记录的是 ③／④.5」反推「④.6 没生效」（§3.3）。
            //     (丙) **本轮无任何比较到达 ④.6**（被 ①～④.5 短路）⇒ **不写** ④.6 痕（零回归）。
            //   【两侧完整方案】留痕比较的是**两份完整候选方案**（而非只取受影响锚批）：
            //     两份都含「其余锚批保持原量」这一**公共部分** ⇒ 其 NonSetup 占用之差**恰等于**两侧 ④.6 增量之差
            //     的相反数 ⇒ `Describe` 文本里的不等式与胜负方向**必然同向**
            //     （这是「数字与文案不得互相打脸」的结构性保证）。
            //   ⚠ 若全部合批候选均被否决，擂主恒为**统一基线**（未被任何合批改写），
            //     ⇒ 「独立排程胜出」由**最后一次**比较给出，且该条**显式标注其范围**（§3.3 逐字
            //       「不得用循环最后的锚点充当全局决策依据」「若只留代表性比较，须显式注明其范围」）。
            //   可比窗口在**此处算一次**（O(资源数×窗口数)），**不进入**上面的逐锚点热路径。
            // 2026-10-26 自报结算：擂台 ≥5 s ⇒ 写一条追溯（**纯观测**，不改任何判定与产出）。
            {
                const long SlowAnchorLoopMs = 5000;
                var anchorLoopMs = swAnchorLoop.ElapsedMilliseconds;
                if (anchorLoopMs >= SlowAnchorLoopMs)
                {
                    var rollbackMs = SolverDiagnostics.HotspotMsTotal(SolverDiagnostics.Hotspot.OccupancyRollback)
                                     - rollbackMsBefore;
                    var rollbackShare = anchorLoopMs <= 0 ? 0d : rollbackMs * 100d / anchorLoopMs;
                    constraints.TraceNotes.Add(new SolveTraceNote
                    {
                        Key = demand.LogicalDemandKey,
                        ReasonCode = "PHASE2_ANCHOR_LOOP_SLOW",
                        Level = "Warning",
                        Message =
                            $"合批擂台慢：本需求 {anchorLoopMs} ms，其中占用回滚 {rollbackMs:F0} ms（{rollbackShare:F0}%）；"
                            + $"锚批候选 {stageBatches.Count} 个，实际试排 {anchorsTried} 个，同PI校验剔除 {piAnchorRejected} 个；"
                            + $"本 Run 回滚日志峰值 {SolverDiagnostics.OccupancyRollbackInsertMax} 条、"
                            + $"被触及资源窗表峰值 {SolverDiagnostics.OccupancyRollbackWindowMax} 条、"
                            + $"回滚调用 {SolverDiagnostics.OccupancyRollbackCalls} 次。"
                    });
                }
            }

            var adoptedByMerge = bestAnchorIndex >= 0;
            // A4：**最终采纳**才 +1（把"试排过/物理可行/比较胜出"三个数彻底分开）。
            if (adoptedByMerge) SolverDiagnostics.CountMergeFinallyAdopted();
            var traceLayer = adoptedByMerge ? bestDecidingLayer : lastReachedLayer;

            if (traceLayer == FrozenLayer.ResourceEfficiency)
            {
                // 擂主侧 / 挑战者侧：采纳合批 ⇒ 用 **decisive\***（最后一次胜负比较的真实对手）；
                //   全部被否决 ⇒ 用**最后一次**比较的两侧（此时擂主恒为统一基线）。
                var incumbentAnchorIndex = adoptedByMerge ? decisiveIncumbentAnchorIndex : -1;
                var incumbentCombinedTasks = adoptedByMerge ? decisiveIncumbentCombinedTasks : null;
                var incumbentIncrement = adoptedByMerge
                    ? decisiveIncumbentNonSetupIncrement
                    : lastIncumbentNonSetupIncrement;
                var challengerAnchorIndex = adoptedByMerge ? decisiveChallengerAnchorIndex : lastChallengerAnchorIndex;
                var challengerCombinedTasks = adoptedByMerge
                    ? decisiveChallengerCombinedTasks
                    : lastChallengerCombinedTasks;
                var challengerIncrement = adoptedByMerge
                    ? decisiveChallengerNonSetupIncrement
                    : lastChallengerNonSetupIncrement;

                if (challengerAnchorIndex >= 0 && challengerCombinedTasks is not null)
                {
                    var incumbentSideTasks = ComposeCandidatePlan(
                        stageBatches, incumbentAnchorIndex, incumbentCombinedTasks, separateProduced);
                    var challengerSideTasks = ComposeCandidatePlan(
                        stageBatches, challengerAnchorIndex, challengerCombinedTasks, separateProduced);

                    var (windowMinutes, windowAvailable) = ResourceEfficiencyEvaluator.ComputeComparableWindow(
                        incumbentSideTasks, challengerSideTasks, constraints);

                    // R2-C：胜负方向 = **两侧 ④.6 增量之差**（仍走 R2-B 的**唯一换算口**，不在调用点自行比大小）。
                    var decisiveIncrementDelta = challengerIncrement - incumbentIncrement;
                    var r2Verdict = ResourceEfficiencyEvaluator.VerdictFromMergeIncrement(decisiveIncrementDelta);

                    var incumbentLabel = incumbentAnchorIndex < 0
                        ? "统一基线（未合批）"
                        : $"擂主锚#{incumbentAnchorIndex}[{AnchorBatchKey(stageBatches, incumbentAnchorIndex)}]";
                    var challengerLabel =
                        $"合批到锚#{challengerAnchorIndex}[{AnchorBatchKey(stageBatches, challengerAnchorIndex)}]";

                    var incumbentBreakdown = ResourceEfficiencyEvaluator.BreakdownFor(
                        incumbentSideTasks, windowMinutes, windowAvailable, constraints);
                    var challengerBreakdown = ResourceEfficiencyEvaluator.BreakdownFor(
                        challengerSideTasks, windowMinutes, windowAvailable, constraints);

                    // `ReleasedCapacityMinutes(擂主侧, 挑战者侧) = 擂主侧 − 挑战者侧`：**正值 = 擂主侧少占**。
                    var released = ResourceEfficiencyEvaluator.ReleasedCapacityMinutes(
                        incumbentBreakdown, challengerBreakdown);

                    // ⑤ 判平的两种含义：**首次**比较时擂主即统一基线 ⇒ 取独立排程候选；
                    //   其后判平 ⇒ **维持擂主**（不换擂主 ⇒ 与「合批必须有可度量改善才被采用」一致）。
                    // R2-C / §八.4：`decisiveByTieBreak` 只在 `adoptedByMerge` 时对应**本次采纳**的那次比较
                    //   （`decisive*` 与 `bestDecidingLayer` 在同一次 `mergeWins` 中一起被覆盖 ⇒ 两者同源）。
                    var byTieBreak = adoptedByMerge && decisiveByTieBreak;
                    var outcome = decisiveIncrementDelta < 0m
                        ? $"挑战者（{challengerLabel}）胜出 ⇒ **合批释放产能**"
                        : decisiveIncrementDelta > 0m
                            ? $"擂主（{incumbentLabel}）胜出 ⇒ 合批多占产能，**维持擂主**"
                            : incumbentAnchorIndex < 0
                                ? "两侧判平（第 ⑤ 层）⇒ 取**统一基线／未合批**（首次比较即该基线）；"
                                  + "**非**因资源效率择优"
                                : byTieBreak
                                    ? "两侧判平（第 ⑤ 层）⇒ 按**稳定 Tie-breaker（锚批键字典序最小者胜）**"
                                      + $"取挑战者（{challengerLabel}）；**非**因资源效率择优"
                                    : $"两侧判平（第 ⑤ 层）⇒ **维持擂主**（{incumbentLabel}）；"
                                      + "**非**因资源效率择优";

                    var scope = !P2StopAtFirstFeasible
                        ? (adoptedByMerge
                            ? "本条代表**决定最终采纳（合批）方案**的那一次比较"
                            : $"全部 {stageBatches.Count} 个合批候选均被否决 ⇒ 维持统一基线（未合批）；"
                              + "本条代表**最后一次**比较（**不代表**本轮全部候选的择优原因）")
                        : (adoptedByMerge
                            ? $"按优先序试排 {anchorsTried}/{stageBatches.Count} 个锚批，首可行且优于独立基线，采纳合并；"
                            : firstFeasibleFound
                                ? $"按优先序试排 {anchorsTried}/{stageBatches.Count} 个锚批；首可行未优于独立基线，采纳独立方案；其后未试"
                                : $"全部 {anchorsTried} 个同PI合格锚批均未物理可行，采纳独立方案；")
                          + "本条只描述已实际试算的比较，不推断未尝试锚批结果";

                    // J13-05：本条留痕里的「④.6 增量」是**哪个口径**的键 —— 由下方 `R-2 排序键口径=…` 段写明，
                    //   否则读者会把「含人工槽增量」当成决定依据（只有**未投影**时它才真是决定依据）。
                    //   ⚠ 口径标记**不插进**「④.6 增量 X 分钟」括号内 —— 既有单测按该子串断言，且值本身未变。

                    var occupancyKeys = incumbentBreakdown.AffectedResources
                        .Concat(challengerBreakdown.AffectedResources)
                        .Distinct()
                        .OrderBy(resourceId => resourceId);

                    constraints.TraceNotes.Add(new SolveTraceNote
                    {
                        Key = demand.LogicalDemandKey,
                        ReasonCode = ResourceEfficiencyEvaluator.VerdictTraceCode(r2Verdict),
                        Message = ResourceEfficiencyEvaluator.Describe(
                                r2Verdict, incumbentBreakdown, challengerBreakdown, incumbentLabel, challengerLabel)
                            + $"｜{scope}"
                            + $"｜擂主={incumbentLabel}（④.6 增量 {incumbentIncrement} 分钟）"
                            + $" vs 挑战者={challengerLabel}（④.6 增量 {challengerIncrement} 分钟）"
                            + $" ⇒ 差值 {decisiveIncrementDelta} 分钟 ⇒ {outcome}"
                            + $"｜决定层={FrozenLayerName(traceLayer)}"
                            + $"｜R-2 排序键口径={(deviceScope is null
                                ? "**含人工槽**（`DeviceResourceIds` 为 `null` ⇒ **未投影** ⇒ 兼容边界）"
                                : "**纯设备**（`DeviceResourceIds` 已投影 ⇒ 按 0号位 J13-05 用于 ④.6 评分分支）")}"
                            + $"｜Tie-breaker={(byTieBreak
                                ? "**已启用**（⑤ 判平 ⇒ 锚批键字典序最小者接管擂主；内容派生、与枚举次序无关）"
                                : "未启用（本次胜负由冻结层目标给出）")}"
                            + $"｜占用键（两侧并集）=[{string.Join(", ", occupancyKeys)}]"
                            // R-2 设备口径留痕（载体 `DomainSolveRequest.DeviceResourceIds`；J13-05 后**已进入择优**）：
                            //   非 null ⇒ 并列写出「纯设备」与「含人工槽」两个**绝对**排序键作对照
                            //     （⚠ 决定依据是上面那对**增量**，不是这两个绝对值），并声明**④.6 择优取纯设备键**；
                            //   复用 `deviceScope`（**同一份集合** ⇒ 留痕所见 = 评分所用，不会两套口径打架）。
                            //   null（未投影）⇒ 拼空串 ⇒ 本条留痕文本**逐字不变**（零回归）。
                            + (deviceScope is null
                                ? string.Empty
                                : "｜" + ResourceEfficiencyEvaluator.DescribeDeviceScope(
                                    ResourceEfficiencyEvaluator.EvaluateDeviceScope(incumbentSideTasks, deviceScope),
                                    incumbentBreakdown.NonSetupOccupiedMinutes, incumbentLabel,
                                    ResourceEfficiencyEvaluator.EvaluateDeviceScope(challengerSideTasks, deviceScope),
                                    challengerBreakdown.NonSetupOccupiedMinutes, challengerLabel))
                            + $"｜本轮共 {r2ReachedCount} 次比较到达 ④.6"
                            + "｜另计（**非本条胜负依据**）：挑战者相对「全部既有锚批原量 + 本需求独立成批」"
                            + $"统一基线的 ④.6 增量 = {challengerIncrement} 分钟；"
                            + $"（擂主侧 − 挑战者侧排序键 = {released} 分钟，>0 表示擂主侧少占）。",
                        Level = "Info"
                    });
                }
            }
            else if (r2ReachedCount > 0)
            {
                // (乙) ④.6 **被执行过**但**没有**决定最终采纳方案 ⇒ 单列第二事实（§3.3 逐字「最低限度区分
                //   『最终被选方案的主决定层』和『本轮实际进行过的④.6比较』两个事实」）。
                constraints.TraceNotes.Add(new SolveTraceNote
                {
                    Key = demand.LogicalDemandKey,
                    ReasonCode = ResourceEfficiencyEvaluator.TraceEvaluatedNotDecisive,
                    Message = "资源效率（④.6）**被执行但未决定最终采纳方案**：本轮共 "
                              + $"{r2ReachedCount} 次比较到达 ④.6（最后一次：擂主={r2LastIncumbentLabel}／"
                              + $"挑战者={r2LastChallengerLabel}）；最终采纳方案由 {FrozenLayerName(traceLayer)} 层决出"
                              + " ⇒ 本层**未**决定取舍，**不得**记为「因资源效率择优」。",
                    Level = "Info"
                });
            }

            // 落定：胜者在**真实上下文**上重跑（独立排程与试排同一调用；合批走真实表 + 自身快照）。
            if (bestAnchorIndex >= 0)
            {
                var landed = TryMergeDemandIntoStageBatch(
                    demand, operations, routingGraph, direction, stageBatches[bestAnchorIndex], constraints,
                    resourceOccupancy, scheduledTasks, allocationTaskShare, demandByKey,
                    planningStart, planningEnd, dynamicMaterialFloor, stageOverlap, occupancyPristine,
                    out _, incomingBatchKey: batchDraftKey);

                if (landed is not null)
                {
                    mergedIntoTask = landed;
                    return new List<FinalTaskDraft>();   // 已并入 Stage 执行批：不产新批的独立 Task
                }

                // 理论不可达（试排已成功且初始上下文相同）⇒ 保守回落独立排程，不静默丢需求。
            }

            mergedIntoTask = null;
            return ScheduleDemandOperations(
                demand, operations, routingGraph, direction, constraints,
                resourceOccupancy, planningStart, planningEnd, dynamicMaterialFloor, stageOverlap,
                batchDraftKey, occupancyPristine);
        }

        // 检测是否可以合并到已有Task
        var candidateTasks = FindMergeableTasks(
            demand, operations, scheduledTasks, constraints, demandByKey, allocationTaskShare,
            requireIdentityPreservingMerge);

        if (candidateTasks.Count > 0)
        {
            // ── 2026-11-10 §7 第2步（0号位《Phase2 安全性能优化 v1.0》§3-B3）──
            //   先按「锚批交期不晚于当前需求且最接近 → 同交期批量小 → 稳定键」排序，**再取第一个**。
            //   ⚠ 本刀**只改"先试谁"，不改成"试几个"**：`TryMergeDemandIntoTask` 失败时是否已完整回滚
            //     尚未核实，0号位 §3-B3 明令"试算失败可能已修改状态，不得裸套 foreach"。
            //     故仍然是**单次尝试**；"依次试到首个可采纳"待回滚安全性核证后再单独一刀。
            //   `LEGACY` 不进入本段 ⇒ 顺序与行为逐字不变。
            if (P2SortAnchors)
            {
                PiStageAnchorPriority.SortSingleOpCandidates(
                    candidateTasks, demand, constraints, demandByKey, allocationTaskShare);
            }

            // ── 2026-11-10 §7 第2步（甲方案）：按已排好的优先序**依次试到首个成功**；硬失败换下一个。
            //   【为什么现在敢循环】已核实 `TryMergeDemandIntoTask` 的**全部 `return null` 出口都返回在
            //     该方法的第一处状态写入之前**（第一处写入 = 份额 `ShareSet`，其后才是占用
            //     `AddOccupancyWindow`）⇒ 失败时**无副作用**，连试多个候选不会留脏状态
            //     （这正是 0号位 §3-B3 要求先核的那一条）。
            //   ⚠ 不写死行号：本文件行号会随改动漂移，上一版此处写的 `:10010` 已失真
            //     （0号位 2026-11-10《Batch_Code_Review_and_Action_Plan v1.0》R03 就此提出质疑）。
            //     判据改为「所有失败出口 vs 第一处写入」的相对位置，并由 `PiAnchorGateTests`
            //     的 `A2_*` 用例直调内部方法实测份额表/占用表/任务表零变化。
            //   `LEGACY` 下 `attemptLimit == 1` ⇒ 只试第一个，与旧行为**逐字等价**。
            var attemptLimit = P2SortAnchors ? candidateTasks.Count : 1;
            for (var attemptIndex = 0; attemptIndex < attemptLimit; attemptIndex++)
            {
            var targetTask = candidateTasks[attemptIndex];

            // ── 2026-11-10 P0-R2（0号位《63c130e1 Batch Code Audit Guidance v1.0》§二）──
            //   原缺陷：先调 `TryMergeDemandIntoTask`（**内部已写份额/占用/时间线**），
            //   成功返回非 null 后再 `FindIndex` 找锚 Task；找不到就 `mergedIntoTask = null` 并
            //   **仍然 return 空列表** ⇒ 上层认定「没合并、没产出」，而状态其实已被改写 ⇒ **静默丢需求**。
            //   0号位 判词：「无论理论不可达与否，应有可鉴别的断言/Fail Closed 与隔离回滚证明，
            //   不可把静默返回当安全兜底。」
            //   ⇒ 把下标查询**前置**：候选本来就是从 `scheduledTasks` 扫出来的引用，正常必然命中；
            //     一旦不命中说明表被并发/别名改过 ⇒ **不试该候选**（零写入）、计异常、本需求照常独立排程。
            //   副作用（正向）：原来成功分支要再 `FindIndex` 一次，现在复用 `targetIndex`，少一次全表扫。
            var targetIndex = scheduledTasks.FindIndex(t => t.FinalDraftId == targetTask.FinalDraftId);
            if (targetIndex < 0)
            {
                SolverDiagnostics.CountMergeAnchorNotFoundInTable();
                continue;
            }

            // 检查合并后是否破坏交期：合并后Duration增加，End时间延后
            // A3/R06：把正排同一个 `planningStart` / `dynamicMaterialFloor` 传进合并守卫，
//   否则「物料可用时间」在合并路径上没有口径（本方法两个参数本身就是从 `TryMergeOrSchedule` 透传下来的）。
            var mergedTask = TryMergeDemandIntoTask(demand, targetTask, routingGraph, constraints, resourceOccupancy, allocationTaskShare, planningEnd, demandByKey, batchDraftKey, occupancyPristine, planningStart, dynamicMaterialFloor);
            if (mergedTask != null)
            {
                // 合并成功：替换scheduledTasks中的旧Task
                //   P0-R2：下标已在本轮循环开头**前置取得**（`targetIndex`）并保证 `>= 0`，
                //     此处不再二次 `FindIndex`（原来那次全表扫是纯浪费，且它的失败分支会静默丢需求）。
                var index = targetIndex;
                if (index >= 0)
                {
                    // ── 2026-10-27 四十一刀：**按需拷贝**，不再就地把入参任务表改掉 ──
                    //   改前：每次试排前先整表拷一遍（275,454 个引用 ≈ 2.2 MB），只为「万一要换一条」。
                    //     实测 PV190：`CloneTaskList` 174,595 次（试排）+ 24,822 次（`SelectBestBatchPlan`），
                    //     合计 384 GB 纯 memcpy ⇒ `TrialPrep` 51,918 ms 里 43,701 ms 就是它。
                    //   改后：只有**真发生合并**才拷。代码库自带的证据（本文件 `BatchAdopt` 处 2026-10-20 结论）：
                    //     整表替换 15,365 次里 **15,307 次逐位完全相同** ⇒ 99.6% 的试排根本没写过任务表。
                    //   【等价性】复制后只替换 `index` 这一项，其余逐元素同序同引用
                    //     ⇒ 与原「就地改试排副本」得到的表**逐位相同**（`List<T>` 拷贝是逐元素赋值）。
                    //   【为什么不改入参】调用方可能传的是**真表**（试排已改为别名，见 `RunBatchPlan` 调用点），
                    //     就地写就会污染真表 ⇒ 必须把新表交回，由调用方决定是否换。
                    var replaced = new List<FinalTaskDraft>(scheduledTasks);
                    replaced[index] = mergedTask;
                    replacedTaskTable = replaced;
                    // ── 2026-11-10 R04（0号位《Batch_Code_Review_and_Action_Plan v1.0》§3-R04 / §4-A2）──
                    //   旧判据：`mergedIntoTask = (mergedTask.PlannedEndTime != targetTask.PlannedEndTime) ? mergedTask : null`
                    //     —— 用「结束时刻是否变化」**推断**是否发生合并。
                    //   反证（`PhaseTwoMergeZeroSideEffectTests.MergeCanSucceed_WhileEndTimeUnchanged`，已实测红→可达）：
                    //     当 `demand.PlannedProcessQty = 0` 而 `NetOutputQty > 0` 时，
                    //     `mergedQty` 不变 ⇒ 时长不变 ⇒ `PlannedEndTime` **不变**；
                    //     但 `Quantity` 已 +NetOutputQty、份额也已写入 ⇒ **合并真实发生**。
                    //   旧判据把它上报成「没有产出」，而任务表其实已被替换 ⇒ **上报与状态不一致**
                    //     （上层按未合并处理，会漏记 demandCompletion / 误判该需求未落定）。
                    //   ⇒ 按**真实采纳事实**上报：`TryMergeDemandIntoTask` 返回非 null 即代表合并成立，
                    //     下面任务表也已替换，两者必须同向。
                    //   ⚠ **这是缺陷修复，不挂在任何模式开关后**（0号位 R04 定性为「已证实代码判据」）。
                    //     影响面：仅当「合并成功且结束时刻恰好不变」时与旧行为不同（输入侧前提：计划加工量 0）。
                    mergedIntoTask = mergedTask;
                }
                else
                {
                    // P0-R2：**现已是不可达分支** —— `index` 直接取自循环开头的 `targetIndex`，
                    //   而 `targetIndex < 0` 的候选在**调用 `TryMergeDemandIntoTask` 之前**就被
                    //   `CountMergeAnchorNotFoundInTable()` + `continue` 挡掉了，不会走到这里。
                    //   保留本分支仅为「万一将来有人改坏前置检查」时的**最后一道可见失败**，
                    //   不再承担任何正常路径语义。
                    mergedIntoTask = null;
                }
                // 不生成新Task
                return new List<FinalTaskDraft>();
            }
            }   // 结束「依次试到首个成功」循环（LEGACY 下 attemptLimit==1 ⇒ 与旧行为逐字等价）
        }

        // 无法合并：正常排程
        mergedIntoTask = null;
        return ScheduleDemandOperations(
            demand,
            operations,
            routingGraph,
            direction,
            constraints,
            resourceOccupancy,
            planningStart,
            planningEnd,
            dynamicMaterialFloor,
            stageOverlap,
            batchDraftKey,
            occupancyPristine);
    }

    /// <summary>
    /// R2-C 留痕用：**锚点身份**的**短标签**（0号位 第六轮 §3.2 逐字要求「含**锚点身份**」）。
    ///   `anchorIndex &lt; 0` ⇒ 统一基线（未合批）；否则 `锚#{index}[{批键}]`。
    ///   批键取该 Stage 执行批首条 Task 的 `StageExecutionBatchDraftKey`（**Stage 内 MES 批身份**，
    ///   缺失再退 `ExecutionBatchDraftKey`、`FinalDraftId`）。
    ///   **只**用于说明文本，**不参与**任何判定（判定仍只在 `PreferStageMerge` 的冻结层比较器内）。
    /// </summary>
    private static string AnchorIdentityLabel(IReadOnlyList<List<FinalTaskDraft>> stageBatches, int anchorIndex)
        => anchorIndex < 0 || anchorIndex >= stageBatches.Count
            ? "统一基线（未合批）"
            : $"锚#{anchorIndex}[{AnchorBatchKey(stageBatches, anchorIndex)}]";

    /// <summary>R2-C 留痕用：锚点所在 Stage 执行批的**MES 批键**（三级退取，只取第一个非空）。</summary>
    private static string AnchorBatchKey(IReadOnlyList<List<FinalTaskDraft>> stageBatches, int anchorIndex)
    {
        if (anchorIndex < 0 || anchorIndex >= stageBatches.Count)
        {
            return "(统一基线)";
        }

        var batch = stageBatches[anchorIndex];
        return batch.Count == 0
            ? "(空批)"
            : batch[0].StageExecutionBatchDraftKey
              ?? batch[0].ExecutionBatchDraftKey
              ?? batch[0].FinalDraftId;
    }

    /// <summary>
    /// R2-C 留痕用：冻结**层身份**的人类可读名（只用于说明文本，不参与判定）。
    /// </summary>
    private static string FrozenLayerName(FrozenLayer layer) => layer switch
    {
        FrozenLayer.Feasibility => "①可行",
        FrozenLayer.Fulfillment => "②履约(延期分钟)",
        FrozenLayer.DueDate => "③交期/更早可行完成",
        FrozenLayer.Setup => "④Setup总量",
        FrozenLayer.EconomicDeviation => "④.5经济软偏离",
        FrozenLayer.ResourceEfficiency => "④.6资源效率",
        _ => "①～④.5均判平且④.6未执行（第⑤层取独立排程）"
    };

    /// <summary>
    /// R2-C 留痕用：组装**一份完整候选方案**（0号位 第六轮 §3.2：留痕必须展示**真实对手**，
    ///   即「该对手胜出时**整个 Domain 会采纳的排程**」，而不是只截取受影响的那个锚批）。
    ///
    ///   · `modifiedAnchorIndex &lt; 0` ⇒ 该方案**未被任何合批改写**（统一基线）
    ///     ⇒ 全部锚批保持原量 ＋ `modifiedPart`（= 本需求独立成批）；
    ///   · 否则 ⇒ 「其余锚批保持原量」＋ 第 `modifiedAnchorIndex` 个锚批替换为 `modifiedPart`（合批后完整链）。
    ///
    ///   ⚠ 两份对照方案因此**共享同一个公共部分**（其余锚批原量）⇒ 其 `NonSetupOccupiedMinutes` 之差
    ///     **恰等于**两侧 ④.6 增量之差的相反数 ⇒ 说明文本里的不等式与胜负方向**必然同向**。
    ///   **只**用于留痕计算，**不**回写 `stageBatches` / `scheduledTasks`（纯读）。
    /// </summary>
    private static List<FinalTaskDraft> ComposeCandidatePlan(
        IReadOnlyList<List<FinalTaskDraft>> stageBatches,
        int modifiedAnchorIndex,
        List<FinalTaskDraft>? modifiedPart,
        List<FinalTaskDraft> separateProduced)
    {
        var plan = new List<FinalTaskDraft>();
        for (var i = 0; i < stageBatches.Count; i++)
        {
            if (i != modifiedAnchorIndex)
            {
                plan.AddRange(stageBatches[i]);
            }
        }

        if (modifiedAnchorIndex < 0)
        {
            plan.AddRange(modifiedPart ?? separateProduced);
        }
        else if (modifiedPart is not null)
        {
            plan.AddRange(modifiedPart);
        }

        return plan;
    }

    /// <summary>
    /// 冻结次级目标的**层身份**（R2-C，0号位 2026-10-14《致1号位第五轮代码审核正式复核回复 v1.0》§三 R2-C）：
    ///   「`RESOURCE_EFFICIENCY_INCREMENT` 不能由『差额非零』推出『本层决定了胜负』」
    ///   ⇒ 必须能**分辨**「该指标存在差异」/「比较器到达 ④.6 层」/「④.6 实际决定采纳方案」三件事。
    ///   本枚举即「比较器**落在哪一层**」的载体：**只有** <see cref="ResourceEfficiency"/> 才允许使用
    ///   「increment／因效率择优」语义留痕。
    ///   <see cref="None"/> = 未落到任何具体层（①～④.5 全平、④.6 亦未执行 ⇒ ⑤ 判平取独立）。
    /// </summary>
    internal enum FrozenLayer
    {
        None = 0,
        Feasibility = 1,
        Fulfillment = 2,
        DueDate = 3,
        Setup = 4,
        EconomicDeviation = 5,
        ResourceEfficiency = 6
    }

    /// <summary>
    /// OWN-P0-02（复审 §三 第 3 步「再对每个候选**联合择优**」）：在「独立排程」与「Stage 合批」两个候选之间裁决。
    ///
    /// 比较顺序与 <see cref="SelectBestRoutingCandidate"/> / <see cref="CompareBatchPlans"/> **逐层同源**
    /// （冻结四层目标，不新增加权目标函数）：
    ///   ① 可行优于不可行（一方排不下 ⇒ 另一方胜）；
    ///   ② 履约：延期短者优先（延期 = 相对**有效交期**的真实分钟数，延期是正式排程结果）；
    ///   ③ 交期：两方均按期且完成时间不同 ⇒ 受 **Direction** 控制 ——
    ///        FORWARD / MIXED → 更早可行完成优先；BACKWARD → 更靠近 Due（完成更晚者）优先；
    ///   ④ 次级：Setup 总量小者优先（合批省换型的业务收益在此层体现）；
    ///   ④.5（**2026-10-14 补齐**，R-2 / 04 BP-R2a-R2b）：**经济软偏离**层 —— 与拆批侧
    ///        `CompareBatchPlans` 的 ④.5 **同层同序**（④ Setup 之后、⑤ 判平之前），
    ///        按 `(区间偏离, Preferred 偏离)` **字典序**取更接近经济软 Min/Max/Preferred 者；
    ///        ⚠ 只在 ①②③④ **全平**时生效 ⇒ **绝不压过**履约/交期/Setup；缺 Valid 经济策略 ⇒ 两侧均 (0,0) ⇒ 本层恒平。
    ///   ⑤ 完全判平 ⇒ 取**独立排程**（= OWN-P0-02 之前的既有行为 ⇒ 零回归；合批必须有可度量的改善才被采用）。
    ///
    /// ⚠ 两个候选同属一条需求、同一 Routing 候选、同一 Direction ⇒ 第 ③ 层不存在「两方方向不同不可比」的情形
    ///   （该判平条件只出现在跨 Routing 候选比较里）。
    ///
    /// AUD-1-R01（2026-10-10）复用：本方法对入参只做「A 是否劣于 B」的**两两比较**，与 A/B 各自是谁无关
    ///   ⇒ 同一套冻结四层目标被直接复用于「**当前擂主 vs 下一个合法锚点候选**」的逐个擂台比较
    ///   （首轮擂主 = 独立排程候选）。判平（⑤）取「不换擂主」= 保守，语义与「判平取独立排程」一致。
    /// </summary>
    private static (FrozenLayer Layer, bool MergeWins) PreferStageMerge(
        bool separateFeasible,
        DateTime separateEnd,
        decimal separateSetup,
        (decimal Range, decimal Preferred) separateEconDev,
        bool mergeFeasible,
        DateTime mergeEnd,
        decimal mergeSetup,
        (decimal Range, decimal Preferred) mergeEconDev,
        LogicalProductionDemand demand,
        ConstraintContext constraints,
        string direction,
        decimal? separateNonSetupOccupiedMinutes = null,
        decimal? mergeNonSetupOccupiedMinutes = null)
    {
        // 判定期上界：客户 DATE ⇒ 交期日整天算按期（0号位 2026-10-31 v3.0:18）。见 `EffectiveDueJudgementBound`。
        var due = constraints.EffectiveDueJudgementBound(demand);
        return ResolveStageMerge(
            separateFeasible,
            mergeFeasible,
            DelayMinutes(separateEnd, due),
            DelayMinutes(mergeEnd, due),
            direction,
            separateEnd,
            mergeEnd,
            separateSetup,
            mergeSetup,
            separateEconDev,
            mergeEconDev,
            separateNonSetupOccupiedMinutes,
            mergeNonSetupOccupiedMinutes);
    }

    /// <summary>
    /// 冻结次级目标的**纯函数比较核**（2026-10-14 从 <see cref="PreferStageMerge"/> 抽出：逐层同序、逐字同判）：
    ///   ① 可行优于不可行 → ② 履约（延期短者优先）→ ③ 交期（均按期时受 `direction` 控制）
    ///   → ④ Setup 总量小者优先 → ④.5 经济软偏离（`Range` 先于 `Preferred` 的字典序）
    ///   → ④.6 资源效率（除 Setup 外占用更少者优先，R-2）→ ⑤ 判平取独立排程。
    ///
    /// 【为什么单独抽出】0号位 2026-10-14《APS V1｜致1号位综合正式审核回复 v1.1》§二.3 逐字要求：
    ///   「先对排序比较函数添加『完工与上层交付相同、真实Setup不同、经济偏离方向相反』的**纯函数级反证**」。
    ///   抽出后 `LPS.APS.Tests`（经 `InternalsVisibleTo`）可**直接**喂入该四元组，
    ///   无需构造整个 `ConstraintContext`/合法日历 ⇒ 层序可被**直接**反证。
    ///
    /// ⚠ `direction` 取值同 <see cref="SchedulingDirectionResolver"/>（`FORWARD` / `BACKWARD` / `MIXED`）。
    /// ⚠ 纯函数：无副作用、不读 Context、不查库。
    /// </summary>
    internal static bool PreferMergeByFrozenLayers(
        bool separateFeasible,
        bool mergeFeasible,
        long delaySeparate,
        long delayMerge,
        string direction,
        DateTime separateEnd,
        DateTime mergeEnd,
        decimal separateSetup,
        decimal mergeSetup,
        (decimal Range, decimal Preferred) separateEconDev,
        (decimal Range, decimal Preferred) mergeEconDev,
        decimal? separateNonSetupOccupiedMinutes = null,
        decimal? mergeNonSetupOccupiedMinutes = null)
        => ResolveStageMerge(
            separateFeasible, mergeFeasible, delaySeparate, delayMerge, direction,
            separateEnd, mergeEnd, separateSetup, mergeSetup, separateEconDev, mergeEconDev,
            separateNonSetupOccupiedMinutes, mergeNonSetupOccupiedMinutes).MergeWins;

    /// <summary>
    /// 同 <see cref="PreferMergeByFrozenLayers"/> 的**同一比较核**，但**额外返回比较器落在哪一层**
    ///   （R2-C：把「比较器到达 ④.6 层」这一事实**独立**暴露出来，供留痕区分
    ///   「该指标存在差异」/「到达 ④.6」/「④.6 决定了胜负」三件事）。
    ///
    /// ⚠ 逐层 `return` 的结构与 <see cref="PreferMergeByFrozenLayers"/> **逐字同序**（后者是它的薄封装）
    ///   ⇒ 层序行为零变化。
    /// ⚠ `Layer == <see cref="FrozenLayer.ResourceEfficiency"/>` **同时**涵盖「④.6 判出胜负」「④.6 判平」
    ///   与「④.6 输入缺项」三种情形 —— 判「是否评价过」由 <see cref="ResourceEfficiencyEvaluator.VerdictFromMergeIncrement"/>
    ///   在调用点给出，本核只负责「**到达了哪一层**」。
    /// </summary>
    internal static (FrozenLayer Layer, bool MergeWins) ResolveStageMerge(
        bool separateFeasible,
        bool mergeFeasible,
        long delaySeparate,
        long delayMerge,
        string direction,
        DateTime separateEnd,
        DateTime mergeEnd,
        decimal separateSetup,
        decimal mergeSetup,
        (decimal Range, decimal Preferred) separateEconDev,
        (decimal Range, decimal Preferred) mergeEconDev,
        decimal? separateNonSetupOccupiedMinutes = null,
        decimal? mergeNonSetupOccupiedMinutes = null)
    {
        // ① 可行优于不可行
        if (separateFeasible != mergeFeasible)
        {
            return (FrozenLayer.Feasibility, mergeFeasible);
        }

        // ② 履约：延期短者优先
        if (delaySeparate != delayMerge)
        {
            return (FrozenLayer.Fulfillment, delayMerge < delaySeparate);
        }

        // ③ 交期：均按期 ⇒ 受 Direction 控制
        if (delaySeparate == 0 && separateEnd != mergeEnd)
        {
            if (string.Equals(direction, SchedulingDirectionResolver.Backward, StringComparison.Ordinal))
            {
                return (FrozenLayer.DueDate, mergeEnd > separateEnd);   // 倒排：不延期前提下更靠近 Due
            }

            return (FrozenLayer.DueDate, mergeEnd < separateEnd);       // FORWARD / MIXED：更早可行完成优先
        }

        // ④ 次级：Setup 总量小者优先
        if (separateSetup != mergeSetup)
        {
            return (FrozenLayer.Setup, mergeSetup < separateSetup);
        }

        // ④.5 经济软偏离（2026-10-14 补齐；与 CompareBatchPlans ④.5 同层同序、同字典序口径）：
        //   只在 ①②③④ 全平时生效 ⇒ 结构性保证**不压过**履约/交期/Setup/可行性。
        //   区间偏离优先于 Preferred 偏离（与 CompareBatchPlans 逐字同序）。
        //   ⚠ 缺 Valid 经济策略时两侧均为 (0,0) ⇒ 本层恒平 ⇒ 对既有夹具零回归。
        //   ⚠ **层序判据（2026-10-14 修订）**：本核被抽出后，层序**已可被纯函数级直接反证** ——
        //     见 `PhaseTwoLayerOrderTests.PL_01`（完工同、Setup 不同、经济偏离方向相反 ⇒ ④ 必须胜过 ④.5）。
        //     · 已实测「把本层临时提到 ② 之前」⇒ `M_12` **红**；
        //     · 早先登记的「④ 与 ④.5 单独相争**不可构造**」**仍然成立**，但**理由更正为结构性**
        //       （2026-10-14 复核）：本函数**逐层 `return`** ⇒ ④.5 **只在 ④ 判平时才被执行** ⇒
        //       「④ 有差异且 ④.5 反向」这一形态**在纯函数级也构造不出**，与 Solver 架构无关。
        //       旧注归因于「③ 已含换型分钟」是 **Solver 级**论证，**不是**真正原因。
        //       ⚠ `PL_01` 检验的是「两者**同时**有差异时 ④ 在先」= **层序本身**，
        //         **不等于**「④ 与 ④.5 单独相争」—— 两者不可混称。
        //     · **不能**据此登记为「业务上不可构造」—— 0号位 §二.3 判词成立：层序已可纯函数级反证。
        if (separateEconDev.Range != mergeEconDev.Range)
        {
            return (FrozenLayer.EconomicDeviation, mergeEconDev.Range < separateEconDev.Range);
        }
        if (separateEconDev.Preferred != mergeEconDev.Preferred)
        {
            return (FrozenLayer.EconomicDeviation, mergeEconDev.Preferred < separateEconDev.Preferred);
        }

        // ④.6 资源效率（**2026-10-14 新增**，R-2 / 0号位《APS V1｜致1号位综合正式审核回复 v1.1》§一.3.2）：
        //   · **业务口径**：资源效率 ＝ **设备有效稼动**；不得靠人为缩小分母 / 扩大生产量抬比率；
        //     Setup 是真实占用但**不是有效加工**，**不得与有效加工混计**，更**不得与第 ④ 层重复计分**。
        //   · **排序键** = `除 Setup 外的占用分钟数`（**越小越好**）。⚠ 本层只在 ④（Setup 总量）**判平**时
        //     才被执行 ⇒ 两侧 Setup **相等** ⇒ `Occupied` 与 `NonSetupOccupied` 在此层**同序**；
        //     取后者是**显式声明**「不与 ④ 重复计分」（§一.2.5 禁止「同一 Setup 改善重复记两次收益」）。
        //   · **不读日历** ⇒ 缺日历事实**不会**把本层伪装成「不可评价」：§一.3.2 逐字「即使两方案用
        //     同一设备，负荷时间、日历空隙、Setup 也可能不同」⇒ 资源集合相同**不构成**不可评价理由。
        //   · **零回归**：两侧均缺该事实（`null`）⇒ 本层判平 ⇒ 回落 ⑤ 取独立排程（= 既有行为）。
        //     现行生产调用（`PreferStageMerge`）**已通电**；纯函数级调用可省参。
        if (separateNonSetupOccupiedMinutes.HasValue && mergeNonSetupOccupiedMinutes.HasValue
            && separateNonSetupOccupiedMinutes.Value != mergeNonSetupOccupiedMinutes.Value)
        {
            return (FrozenLayer.ResourceEfficiency,
                    mergeNonSetupOccupiedMinutes.Value < separateNonSetupOccupiedMinutes.Value);
        }

        // ⑤ 判平 ⇒ 保守取独立排程。
        //   ⚠ **层身份仍是 ④.6**（R2-C）：「比较器到达 ④.6 层」是**独立事实** —— ④.6 **判平**（两侧增量相等）
        //     与 ④.6 **输入缺项**（任一侧 `null`）都**不得**被当作「没到过本层」，否则留痕会把
        //     「确实评价且判平」误记成沉默，或把缺项伪装成「本层不可评价」。
        //     判「评价结论」（INCREMENT / NO_INCREMENT / DATA_MISSING）由调用点用
        //     `ResourceEfficiencyEvaluator.VerdictFromMergeIncrement(增量)` 给出。
        return (FrozenLayer.ResourceEfficiency, false);
    }

    /// <summary>
    /// **R2-C / §八.4（2026-10-15）：等价合批锚点的稳定 Tie-breaker**（**纯函数**，无副作用、不读 Context、
    ///   不查库 ⇒ 可被 `LPS.APS.Tests` 经 `InternalsVisibleTo` **直接**反证）。
    ///
    /// 【触发条件（全部满足才由挑战者接管擂主）】
    ///   · 冻结层比较**未判挑战者胜**（`mergeWins == false`）；
    ///   · 比较**落点仍是 ④.6**（`layer == <see cref="FrozenLayer.ResourceEfficiency"/>`）
    ///     —— 即 ①～④.5 全平且 ④.6 **判平**（两侧增量相等）或 ④.6 **输入缺项**；
    ///   · 挑战者**确实是合法合批候选**（`challengerFeasible`）；
    ///   · 擂主**已是某合批锚点**（`incumbentAnchorIndex >= 0`）
    ///     —— 擂主仍是**统一基线**时**不**接管（判平取独立排程）；
    ///   · 挑战者锚批键**字典序严格小于**擂主锚批键（`StringComparer.Ordinal`）。
    ///
    /// 【为什么必须做】不做时，「完全判平」的胜者 = **先被枚举**的锚点 ⇒ 结果依赖
    ///   `FindMergeableStageBatches` 的 `groups.Values` 次序（`scheduledTasks` 的**插入次序**；
    ///   Phase4 局部修复会在表尾追加 Task ⇒ 该次序**可漂移**）⇒ 违反 §八.4
    ///   「最终合法方案和关键事实应不因**普通枚举顺序**漂移」。
    ///
    /// 【为什么用锚批键】`AnchorBatchKey` = `StageExecutionBatchDraftKey` → `ExecutionBatchDraftKey`
    ///   → `FinalDraftId` 三级退取；前两级 = `SEB|EB|{logicalDemandKey}|{ordinal:D3}|{stage}` /
    ///   `EB|{logicalDemandKey}|{ordinal:D3}` —— `ordinal` 由**同需求内**份额次序给出，
    ///   **不**取全局枚举位置 ⇒ 内容派生、次序无关。
    ///
    /// 【边界（**不得**越界）】
    ///   · 本函数**只**改「两个等价合批锚点之间」的取舍；**不**改「合批 vs 独立排程」的判据
    ///     （擂主为统一基线时判平仍取独立排程 ⇒ 「合批须有可度量改善才被采用」逐字不变）。
    ///   · 判平**不改变层身份**（仍为 ④.6）⇒ 留痕走 (甲) 分支，但结论由两侧增量之差（= 0）给出
    ///     ⇒ `TraceNoIncrement`（「指标相同／无增量差异」）⇒ **不得**误报「因资源效率择优」。
    ///   · 接管后**必然**在真实上下文重跑落定（调用点 `if (mergeWins)` 分支的既有行为）⇒ 不产生半成品状态。
    /// </summary>
    internal static bool PreferChallengerOnTie(
        bool mergeWins,
        FrozenLayer layer,
        bool challengerFeasible,
        int incumbentAnchorIndex,
        string challengerAnchorKey,
        string incumbentAnchorKey)
        => !mergeWins
           && layer == FrozenLayer.ResourceEfficiency
           && challengerFeasible
           && incumbentAnchorIndex >= 0
           && string.CompareOrdinal(challengerAnchorKey, incumbentAnchorKey) < 0;

    /// <summary>
    /// 第4轮Merge修复：查找可合并的已有Task
    /// 条件：Material/Operation/工艺相容、Resource相同、时间窗口邻近
    /// 第5轮修复：多工序Demand必须检查完整Routing兼容性
    /// </summary>
    private List<FinalTaskDraft> FindMergeableTasks(
        LogicalProductionDemand demand,
        List<OperationNode> operations,
        List<FinalTaskDraft> scheduledTasks,
        ConstraintContext constraints,
        Dictionary<string, LogicalProductionDemand> demandByKey,
        Dictionary<string, List<(string DemandKey, decimal ShareQty)>> allocationTaskShare,
        bool requireIdentityPreserving = false)
    {
        var candidates = new List<FinalTaskDraft>();

        // 第5轮修复：多工序场景不能Merge到单一Task
        // Merge只适用于单工序Demand，多工序必须独立排程保证DAG完整性
        if (operations.Count != 1)
        {
            return candidates; // 多工序不支持Merge
        }

        // ── 2026-11-09 第一刀A（0号位《BOM并行期 Phase2 安全性能优化 v1.0》§2-A2）──
        //   无 PI ⇒ 不存在「同 PI 的真实合批锚点」，扫完整张历史 Task 表也找不到 ⇒ **O(1) 直接返回**。
        //   ⚠ 只短路「跨需求合批」，**不短路独立排程、拆批与 Routing**：本需求照常产 Task、照常判未排，
        //     也照常可被 MES 判定资格。仅新模式启用；LEGACY 走原全表扫描，行为逐字不变。
        // A6 正交拆分：本快路由 `P2SingleOpNoPiFastPath` 单独控制（缺省 = `P2FilterByPi`，语义不变），
        //   以便用 `APS_P2_SINGLEOP_FASTPATH=0` 关掉它、单独量出它自己的增量（S1 vs S2）。
        if (P2SingleOpNoPiFastPath && string.IsNullOrWhiteSpace(demand.ProductionInstructionNo))
        {
            SolverDiagnostics.CountSingleOpMergeSkippedNoPi();
            return candidates;
        }

        var targetOp = operations[0];

        // ── 2026-10-27 三十六刀（**已撤销**）：曾在此做「同输入去重」，实测无效 ──
        //   去重键里含 `TargetStage / TargetOp / TargetRoute / TargetPathId` ⇒ **每个候选工艺路径的键都不同**，
        //   PV190 实测 43,488 次调用只有 180 次命中（0.4%）⇒ 等于没缓存，只剩一份脏缓存风险。故整体撤销。
        //   （保留下方三十七刀的循环不变量外提 —— 那条与去重无关，判据逐字不变。）

        // 遍历已排程的Task，找同Material、同Operation的Task
        // 2026-10-20 五次定位：单工序 Merge 目标查找耗时（逐候选全扫全量任务表；纯观测）。
        // 2026-10-27 三十七刀：把循环不变量提到循环外（`targetOp.StageCode ?? string.Empty` 原来每次迭代
        //   都要读一次属性 + 判空）。判据逐字不变 —— 原来比较的就是这个表达式的结果。
        var targetStageCode = targetOp.StageCode ?? string.Empty;
        long swFindTasks = SolverDiagnostics.HotspotStart();

        // ── 2026-10-27 三十九刀：**多核分段扫**（结果逐位相同，见下方分段参数处的证明）──
        //   【实测理由】PV190 10 分钟档本方法 **150,373 ms / 45,620 次 = Phase2 墙钟的 37%**，
        //     单次 3,296 µs ÷ 25 万条 = 13 ns/条。这是**纯指针追逐**（每条只看 `MaterialId` 就出局），
        //     单线程吃的是内存延迟，而机器是 Xeon Gold 5220R ×2（48 核 / 96 线程）、256 GB，
        //     实测 RSS 只用了 5 GB、求解器自身单线程 ⇒ **几十个核全程闲着**。
        //   【为什么可以并发】本方法对外部状态**纯读**：只读 `task` 的 `{ get; init; }` 自动属性、
        //     `constraints.LockedTasks`（`PhaseOneConstraintBuilder:1310` 一次性建好后全仓只读）、
        //     `demandByKey`（同一次 Run 内不变）；唯一写入是各自的本地区间缓冲。
        //   【为什么结果逐位相同】把 `[0, Length)` 切成**连续且有序**的 K 段，各段内部**按下标升序**过滤，
        //     最后**按段序**拼接 ⇒ 输出序列与单线程顺序扫**逐元素相同**（顺序 = 任务表次序，判据一字未改）。
        const int ParallelMinLength = 50_000;   // 低于此长度并行调度开销摊不平（单段 ~25 万条才有 3 ms 可摊）
        const int ParallelMaxParts = 16;        // 上限：run21 试过 32（开发机落到 20 段）⇒ 更慢，退回 16
        const int ParallelMinChunk = 12_000;    // 段太小则每段的并行调度开销占比过高

        // 2026-10-27 四十三刀：**候选并行期间必须退回串行**。
        //   外层已经在 ~6.8 个候选上并行，若这里再分 16 段 ⇒ 6.8 × 16 ≈ 109 个线程抢 20 个逻辑核，
        //   正是四十刀（并行整表拷贝）翻车的同一种病：全部热点一起变慢、总 CPU 反而涨。
        //   ⇒ 外层并行时本层按单线程顺序扫（判据与输出次序不变，只是不再分段）。
        if (scheduledTasks.Count >= ParallelMinLength && !_candidateParallelActive)
        {
            // 2026-10-27 三十九刀：段数跟**本机核数**走，不硬写死。
            //   生产 = Xeon Gold 5220R ×2（48C/96T，双路 NUMA）、开发 = 20 逻辑核。
            //   `ParallelMaxParts` 兜住「段多到抢内存控制器反而变慢」的上界。
            int parts = Math.Min(
                Math.Min(ParallelMaxParts, Environment.ProcessorCount),
                scheduledTasks.Count / ParallelMinChunk);
            int chunk = scheduledTasks.Count / parts;
            var buffers = new List<FinalTaskDraft>[parts];
            Parallel.For(0, parts, p =>
            {
                int lo = p * chunk;
                int hi = p == parts - 1 ? scheduledTasks.Count : lo + chunk;
                var local = new List<FinalTaskDraft>();
                ScanMergeCandidateRange(
                    scheduledTasks, lo, hi, local,
                    demand, targetOp, targetStageCode, requireIdentityPreserving, constraints, demandByKey,
                    allocationTaskShare);
                buffers[p] = local;
            });

            for (int p = 0; p < parts; p++)
            {
                candidates.AddRange(buffers[p]);
            }
        }
        else
        {
            ScanMergeCandidateRange(
                scheduledTasks, 0, scheduledTasks.Count, candidates,
                demand, targetOp, targetStageCode, requireIdentityPreserving, constraints, demandByKey,
                allocationTaskShare);
        }

        SolverDiagnostics.HotspotEnd(swFindTasks, SolverDiagnostics.Hotspot.MergeFindTasks);

        // A6（§4-A6 / §7.5）：单 Op 扫描三量 —— 扫了几次、扫过多少元素、留下几个候选。
        //   此前单 Op 一侧只有「快路跳过了几次」（`SingleOpMergeSkippedNoPi`），
        //   没扫时省了多少完全是黑盒 ⇒ 无法给 S1→S2 的增量做定量归因。
        SolverDiagnostics.CountSingleOpScan(scheduledTasks.Count, candidates.Count);

        return candidates;
    }

    /// <summary>
    /// 2026-10-27 三十九刀：`FindMergeableTasks` 的**单区间**过滤体（`[lo, hi)` 按下标升序）。
    ///   抽出来只为让分段并发与整段顺序扫**共用同一份判据**（判据只有一份，不可能两处漂移）。
    ///   纯读外部状态，只往 <paramref name="sink"/> 追加 —— 并发安全的前提。
    /// </summary>
    private static void ScanMergeCandidateRange(
        List<FinalTaskDraft> table,
        int lo,
        int hi,
        List<FinalTaskDraft> sink,
        LogicalProductionDemand demand,
        OperationNode targetOp,
        string targetStageCode,
        bool requireIdentityPreserving,
        ConstraintContext constraints,
        Dictionary<string, LogicalProductionDemand> demandByKey,
        Dictionary<string, List<(string DemandKey, decimal ShareQty)>> allocationTaskShare)
    {
        // 2026-10-27 三十八刀：改用 `Span` 下标遍历（不再走 `List` 枚举器：省掉每次 `MoveNext` 的版本号
        //   比对与 `Current` 取值，语义逐字等价 —— 仍然是「按下标 0..Count-1 顺序扫同一批引用」）。
        var tasks = CollectionsMarshal.AsSpan(table);
        for (int ti = lo; ti < hi; ti++)
        {
            var task = tasks[ti];

            // ── 2026-10-27 三十四刀：**廉价字段比较前置**（语义逐字等价，只改判定顺序）──
            //   【实测理由】PV190 实测本方法 25,852 次 × 4,244 µs = 109,726 ms（≈18% 全程），
            //     而它是**逐条全扫任务表**（现场 18.5 万条）⇒ 约 23 ns/条 × 18.5 万 = 4.2 ms/次。
            //   旧顺序把最贵的判据放在最前：`LockedTasks.ContainsKey((源单, Stage, Operation))`
            //     —— 一次三字符串元组哈希，对**全表每一条**都要付；而四个字段比较（两 int + 两串相等）
            //     绝大多数情况下第一条 `MaterialId` 不等就已出局。
            //   ⚠ 这些判据**全部是纯过滤**（无副作用、彼此不依赖）⇒ 任意重排**结果逐位相同**；
            //     `LockedTasks` 判据本身一字未改，只是挪到最后。
            // Material必须相同
            if (task.MaterialId != demand.MaterialId) continue;

            // FactoryId必须相同
            if (task.FactoryId != demand.FactoryId) continue;

            // ── P1-01（0号位 2026-10-08 §八）：多批需求下 Merge 必须**保持执行批身份** ──
            //   目标 Task 若已归属某个执行批，合并后只能沿用**目标**批键 ⇒ 本批身份丢失
            //   ⇒ 只接受「尚未归属任何执行批」的目标（合并后采用本批键，见 TryMergeDemandIntoTask）。
            //   2026-10-27 三十八刀：本判据**下移**到两道 int 比较之后（判据本身未改）—— 绝大多数任务
            //     在 `MaterialId` 上就已出局，不必再去读引用字段 `ExecutionBatchDraftKey`。
            if (requireIdentityPreserving && task.ExecutionBatchDraftKey is not null)
            {
                continue;
            }

            // Stage和Operation必须完全匹配
            if (task.StageCode != targetStageCode) continue;
            if (task.OperationCode != targetOp.OperationCode) continue;

            // ── P0-01（0号位 2026-10-09《APS_V1_2_20261009.md》§三）：**既成事实锁定 Task 不得作为 Merge 目标** ──
            //   锁定 Task（Execution / Firm / Frozen / Manual）是**原地继承的硬锚点**，其 PlannedEndTime
            //   与数量不得被任何候选合批延长 / 改写。此前本方法只按 Material/Stage/Operation/Route/Path/身份
            //   筛选，**不检查目标是否锁定** ⇒ 候选评分、路径择优乃至最终域失败都可能被污染。
            //   虽然 Phase5 事后核查锁定时间，但**不能把「事后发现」当作「允许进入候选」的理由**（复审判词）。
            //   判据 = (SourceDraftId, StageCode, OperationCode) 命中 `LockedTasks`（P0-02：键域含 StageCode）。
            //   2026-10-27 三十四刀：本判据**下移**到四道廉价过滤之后（判据本身未改，见上方说明）。
            if (constraints.LockedTasks.ContainsKey(
                    (task.SourceDraftId, task.StageCode ?? string.Empty, task.OperationCode ?? string.Empty)))
            {
                continue;
            }

            // ── P0-06（0号位 2026-10-07 (5).md）：**跨 Path 不得 Merge** ──
            //   评估 Routing A 时若把既有 Routing B 的 Task 当成合并目标，会保留 target 的
            //   (RouteCode, PathId, ExecutionBatchDraftKey) ⇒ 同一 Execution Batch 里混入另一条 Path 的
            //   节点与资源，违反「每个 Execution Batch 只允许一条完整 Path」。
            //   两条 Path 存在**同名工序码**时（OP10 在 A、B 各一份）本检查是唯一拦截点。
            if (!string.Equals(task.RouteCode ?? string.Empty, targetOp.RouteCode ?? string.Empty, StringComparison.Ordinal))
            {
                continue;
            }
            if (task.PathId != targetOp.PathId)
            {
                continue;
            }

            // S29：执行起点一致性校验——不同执行起点不得合批，避免已完成工序被重新排产
            // 反查候选Task的来源Demand，比较 StartStageCode / StartOperationCode
            if (!demandByKey.TryGetValue(task.SourceDraftId, out var sourceDemand))
            {
                continue; // 无法追溯来源 demand，保守不 merge
            }

            // 2026-11-09 第一刀A 守卫（0号位 §2-A2）：**来源需求 PI 必须与当前需求一致**。
            //   跨 PI 只能按 Setup 连续生产，不得合成同一执行批 / MES 工单。
            //   `Ordinal` 精确比较：不 Trim、不折大小写 —— 不做规范化以免制造虚假"同 PI"。
            // A6 正交拆分：来源 PI 守卫由 `P2SourcePiGuard` 单独控制（缺省 = `P2FilterByPi`）。
            if (P2SourcePiGuard
                && (string.IsNullOrWhiteSpace(sourceDemand.ProductionInstructionNo)
                    || !string.Equals(sourceDemand.ProductionInstructionNo,
                                      demand.ProductionInstructionNo, StringComparison.Ordinal)))
            {
                continue;
            }

            // ── 2026-11-10 P0-03（0号位《审核与下一轮指令 v1.0》§4）──
            //   **只看 `SourceDraftId` 不足以证明整批同 PI**：该 Task 可能此前已吸收多条需求
            //   （`allocationTaskShare[FinalDraftId]` 里有多条成员）。任一份额成员 PI 缺失、
            //   查不到、或与当前需求不一致 ⇒ **本 Task 不得作为同 PI 合批锚点**。
            //   ⚠ 只读份额表，不修改；不放宽任何既有锁/Stage/Route/资源门禁。`LEGACY` 不进入本段。
            //
            //   ── 2026-11-10 A1（0号位《Batch_Code_Review_and_Action_Plan v1.0》§4-A1 / R02）补齐 ──
            //   原先只核「查不到 / PI 空 / PI 不一致」三类，仍漏**份额成员自身**的两类资格：
            //     ① 同一 `DemandKey` 在份额里出现两次（重复计份额会破坏 ΣShare 闭合）；
            //     ② 成员是 A/B 连续份额（`IsContinuation`）或不拆不合（`NoSplitMerge`）。
            //   这两类对**代表源需求**已在 `:8804-8808` 拦过，但对**历史成员**没有任何拦截
            //   ⇒ 一条此前并入了被禁止合批需求的 Task，仍会被当成本轮合法锚点。
            //   A1 逐字要求「任一缺键、PI空、不同PI、重复同Demand份额、继续执行／NoSplitMerge
            //   等**不得在筛选阶段放行**」，故在此统一并入同一道守卫（同向拒绝，不新增放行分支）。
            if (P2SourcePiGuard && allocationTaskShare is not null
                && allocationTaskShare.TryGetValue(task.FinalDraftId, out var anchorShares)
                && anchorShares is { Count: > 0 })
            {
                var identityBroken = false;
                HashSet<string>? seenMembers = anchorShares.Count > 1
                    ? new HashSet<string>(StringComparer.Ordinal)
                    : null;

                foreach (var (memberKey, _) in anchorShares)
                {
                    // ① 同一需求重复登记份额 ⇒ 该批身份不可信。
                    if (seenMembers is not null && !seenMembers.Add(memberKey))
                    {
                        identityBroken = true;
                        break;
                    }

                    // ② 成员必须可追溯、有可信 PI、且与当前需求同 PI。
                    if (!demandByKey.TryGetValue(memberKey, out var member)
                        || string.IsNullOrWhiteSpace(member.ProductionInstructionNo)
                        || !string.Equals(member.ProductionInstructionNo,
                                          demand.ProductionInstructionNo, StringComparison.Ordinal))
                    {
                        identityBroken = true;
                        break;
                    }

                    // ③ 成员自身不得是 A/B 连续份额或不拆不合需求。
                    if (member.IsContinuation || member.NoSplitMerge)
                    {
                        identityBroken = true;
                        break;
                    }
                }

                if (identityBroken)
                {
                    SolverDiagnostics.CountSingleOpAnchorMixedPiRejected();
                    continue;
                }
            }
            // P0-07：连续份额任务不能被普通 Merge 吸收，自由份额也不得并入连续份额任务（保逐工单身份）。
            // NoSplitMerge（不拆不合）显式落实：任一侧带该标记都不得合批。
            if (sourceDemand.IsContinuation || demand.IsContinuation
                || sourceDemand.NoSplitMerge || demand.NoSplitMerge)
            {
                continue;
            }
            if (!string.Equals(demand.StartStageCode, sourceDemand.StartStageCode, StringComparison.Ordinal))
            {
                continue; // 不同 StartStage，不 merge
            }
            if (!string.Equals(demand.StartOperationCode, sourceDemand.StartOperationCode, StringComparison.Ordinal))
            {
                continue; // 不同 StartOperation，不 merge
            }

            sink.Add(task);
        }
    }

    /// <summary>
    /// 2026-10-19 性能整改：把 <paramref name="scheduledTasks"/> 按 <c>ExecutionBatchDraftKey</c> 分组。
    ///
    /// 与 <see cref="FindMergeableStageBatches"/> 首段**逐字同源**（同判据、同插入序），抽出来是为了让调用方
    /// 在**候选循环外只建一次**。原实现每次进 <see cref="FindMergeableStageBatches"/> 都重建一次，而本方法
    /// 在**每个 Routing 候选试跑**里都会被调用（`RunDemandSchedule` → `TryMergeOrSchedule`）——
    /// 同一份任务表被整表重建「候选数」遍。
    ///
    /// 实测（2026-10-19 基准 `正式基准_规模扫描_热点定位`，resources=16 / FinalTask=11,124）：
    /// 该段 8,764 ms = ΣPhase 的 **14.6%**，且随规模约 **N^2.5**（1,523 ms@5,634 → 8,764 ms@11,124）。
    ///
    /// ⚠ 返回的字典与其中的 `List` 由调用方**只读**共享（`stageBatches` 全程纯读，见 `:5264` 的约定）。
    ///
    /// ── 2026-10-20 十四刀：**容器复用**（语义逐字不变，只省分配）──
    ///   16k 档实测本方法被调用 **17,774** 次、每次 22,296 条 ⇒ 18,894 ms = ΣPhase 的 **30.1%**
    ///   （撤销 `taskIndexById` 之后，`PrepIndex` 里只剩它一家）。
    ///   每次调用原本要：新建一个 `Dictionary`（随插入反复扩容重哈希）＋ **约 4,226 个 `List` 对象**
    ///   （批分组数）。17,774 次累计 ≈ 7,500 万个 `List` 分配，是 GC 暂停 9.9 s（15.8%）的主要来源之一。
    ///   现在：字典与桶 `List` 各保留一份实例，每次 `Clear()` 后**按原插入次序重新填充**
    ///   ⇒ `Dictionary` 的枚举序仍等于「首次出现次序」（`Clear()` 会重置空闲链，插入序即枚举序），
    ///   桶内次序仍等于任务表次序 ⇒ **与每次新建逐字等价**，只是不再反复分配。
    ///   ⚠ 复用前提：`stageBatches` 只活在一次 `TryMergeOrSchedule` 调用内（全部消费点见 `:5153-5648`，
    ///     无一处把桶列表存进任何长生命周期结构）⇒ 下一次重建时上一批的引用已全部失效。
    ///
    /// ── 2026-10-20 十五刀：**跨批增量维护**（语义逐字等价，见方法体内证明）──
    ///   14k 刀之后 `PrepIndex` 仍有 **6,172 ms（12.1%）**，全部是「每批把全表 22,296 条重扫一遍」。
    ///   现在用「逐引用前缀比对 + 只补尾部」替代整表重建：
    ///     16k 档两次复跑 `PrepIndex` **6,172 → 1,913 / 1,577 ms**；ΣPhase 同机复跑 **51,751 → 47,201 ms**。
    /// </summary>
    private Dictionary<string, List<FinalTaskDraft>> BuildBatchGroupsIndex(
        List<FinalTaskDraft> scheduledTasks,
        bool useCache = true,
        bool rebindOwner = true)
    {
        // ── 2026-10-20 十五刀：**增量维护**（语义逐字等价，只省重复劳动）──
        //   16k 档实测：本方法原先每次扫全表 22,296 条、共 35,548 次 ⇒ `PrepIndex` **6,172 ms（12.1%）**。
        //   而相邻两批之间任务表**绝大多数只是尾部追加**（上一批新排出的 Task 追加到末尾）。
        //   现在先做一次 O(N) **逐引用前缀比对**：
        //     · 前缀逐引用相同 ⇒ 只把尾部新增的 Task 补进已有分组（O(新增数)），不重建；
        //     · 前缀不同（真发生过摘除 / 回退 / 整表换）⇒ 回落到原「清空重建」，与改前**逐字一致**。
        //   **等价性证明**（字典键序 = 各键在任务表中**首次出现**的次序）：
        //     ① 前缀逐引用相同 ⇒ 已有键的首次出现位置不变 ⇒ 键序不变；
        //     ② 尾部新任务若属**已有键** ⇒ 追加进该桶；其首次出现仍在前面 ⇒ 键序不变；
        //     ③ 尾部新任务若属**新键** ⇒ 插到字典末尾；其首次出现就在尾部，且在它之前的键都已存在
        //        ⇒ 键序与全量重建逐字相同。
        //     桶内次序恒为「任务表次序」：增量只往桶尾追加，而尾部任务在任务表里本就更靠后。
        //   ⚠ `useCache:false` 专供试排路径（`RunDemandSchedule` 的 `prebuiltGroups == null` 分支）：
        //     那里的任务表是**试排副本**，颜色必须隔离，**绝不能**污染真实表的索引缓存 ——
        //     故现建一个独立字典、连桶池都不碰（该路径 16k 档实测 0 次，不构成成本）。
        if (!useCache)
        {
            return BuildBatchGroupsFresh(scheduledTasks);
        }

        long swInc = SolverDiagnostics.HotspotStart();
        // 2026-10-27 形状探针：前缀比对 + 尾部追加要扫的长度 = 表长 − 快照长。纯观测。
        SolverDiagnostics.CountBatchGroupPrefixGapShape(scheduledTasks.Count - _batchGroupsSnapshot.Count);
        var canAppendTail = _batchGroupsSnapshotValid
            && _batchGroupsSnapshot.Count <= scheduledTasks.Count
            && IsPrefixSameReferences(_batchGroupsSnapshot, scheduledTasks);

        // 2026-10-20 二十八刀：**非权威表（试排副本）**走**覆盖层**。
        //   副本 = 真表拷贝 + 同一 `RunBatchPlan` 内前几批追加的 Task。共享索引镜像的是真表那一段，
        //   把副本尾巴**临时**并进共享索引即可得到「副本此刻的正确分组」，跑完按桶长度回滚。
        //   于是：既不用整表重建（实测 8,334 × 913 µs），也不用克隆（实测 8,334 × 583 µs）。
        //   前缀对不上（副本被摘过 / 中间插过，实测 76 次）⇒ 覆盖层不成立，独立建一份。
        if (!rebindOwner)
        {
            if (!_batchGroupsOverlayActive || !canAppendTail)
            {
                SolverDiagnostics.CountBatchGroupReconcileOutcome(
                    _batchGroupsSnapshotValid && _batchGroupsSnapshot.Count > scheduledTasks.Count ? 7 : 8);
                SolverDiagnostics.HotspotEnd(swInc, SolverDiagnostics.Hotspot.BatchGroupIncremental);
                long swTrialFresh = SolverDiagnostics.HotspotStart();
                var trialGroups = BuildBatchGroupsFresh(scheduledTasks);
                SolverDiagnostics.HotspotEnd(swTrialFresh, SolverDiagnostics.Hotspot.BatchGroupTrialFresh);
                return trialGroups;
            }

            // 同一 `RunBatchPlan` 内**逐批各建一次**分组索引（`batchGroupsIndex` 在批循环内声明）。
            //   ⚠ 2026-10-27 三十三刀之前的写法是「先把上批并进去的尾巴整条退掉，再按副本此刻的内容整条重并」，
            //     理由是「否则尾巴会被叠加两遍」。该写法已废止 —— 见下方改写说明与实测数字。
            long swOverlay = SolverDiagnostics.HotspotStart();
            long swOverlayRestore = SolverDiagnostics.HotspotStart();
            // ── 2026-10-27 三十三刀：同一次 `RunBatchPlan` 内**只并增量**，不再整条退回重并 ──
            //   【实测理由】PV190 10 分钟档实测 `BatchGroupTrialOverlay` = 72,499 次 × 1,319 µs = 95,598 ms，
            //     其中**撤销 74,538 ms（78%）**、并入 21,061 ms；被搬运的尾巴**平均 1,973 条、峰值 16,120 条**。
            //   根因：本方法在批循环内被逐批调用，而副本表 = 真表 + 本需求**前几批已排出的任务**
            //     ⇒ 第 b 批的尾巴 = 前 b 批累积量；旧写法每批都「整条退回（O(尾) 字典操作）+ 整条重并」，
            //     一条需求要付 Σ_b O(尾巴_b) ≈ O(B²·T/2) 次搬运，批越多越亏。
            //   新写法：上一次并进去的那段先逐**引用**验证（顺序读 2.7 ns/条，比字典操作便宜约 50 倍）；
            //     没变 ⇒ 只并 `[已并到, Count)` 这段增量；变了 / 表变短 ⇒ 退回整条重并，与改前**逐字等价**。
            //   ⚠ 不能「无条件只并增量」：合批落定会**摘掉锚点批、追加合批链**，尾巴中段可能被改写，
            //     而前缀比对（`canAppendTail`）只保证 `[0, 快照长度)` 未变 ⇒ 尾巴必须单独验证。
            var tailFrom = _batchGroupsSnapshot.Count;
            var tailRefs = _batchGroupsOverlayTailRefs;
            var reuseTail = _batchGroupsOverlayAppendedTo >= tailFrom
                            && scheduledTasks.Count >= _batchGroupsOverlayAppendedTo
                            && tailRefs is not null
                            && tailRefs.Count == _batchGroupsOverlayAppendedTo - tailFrom
                            && IsRegionSameReferences(scheduledTasks, tailFrom, tailRefs);

            if (reuseTail)
            {
                // 尾巴没变 ⇒ 覆盖层仍然只多出「上一次之后新增的那几条」，只并这一段。
                SolverDiagnostics.HotspotEnd(swOverlayRestore, SolverDiagnostics.Hotspot.BatchGroupOverlayRestore);
                SolverDiagnostics.CountBatchGroupOverlayTailShape(
                    scheduledTasks.Count - _batchGroupsOverlayAppendedTo);
                AppendBatchGroupsOverlayTail(scheduledTasks, _batchGroupsOverlayAppendedTo);
            }
            else
            {
                RestoreBatchGroupsOverlay();
                SolverDiagnostics.HotspotEnd(swOverlayRestore, SolverDiagnostics.Hotspot.BatchGroupOverlayRestore);
                SolverDiagnostics.CountBatchGroupOverlayTailShape(scheduledTasks.Count - tailFrom);
                AppendBatchGroupsOverlayTail(scheduledTasks, tailFrom);
            }
            SolverDiagnostics.HotspotEnd(swOverlay, SolverDiagnostics.Hotspot.BatchGroupTrialOverlay);
            SolverDiagnostics.HotspotEnd(swInc, SolverDiagnostics.Hotspot.BatchGroupIncremental);
            return _batchGroupsReuse;
        }

        if (canAppendTail)
        {
            for (int i = _batchGroupsSnapshot.Count; i < scheduledTasks.Count; i++)
            {
                AddToGroup(_batchGroupsReuse, scheduledTasks[i]);
                _batchGroupsSnapshot.Add(scheduledTasks[i]);
            }

            // 2026-10-20 二十八刀：只有**权威真表**才能接管归属（试排副本在上一分支就走了，不到这里）。
            if (rebindOwner) _batchGroupsSnapshotOwner = scheduledTasks;
            SolverDiagnostics.HotspotEnd(swInc, SolverDiagnostics.Hotspot.BatchGroupIncremental);
            return _batchGroupsReuse;
        }

        SolverDiagnostics.HotspotEnd(swInc, SolverDiagnostics.Hotspot.BatchGroupIncremental);

        // 2026-10-20 二十九次定位：登记重建触发原因（只计次数）。
        SolverDiagnostics.CountBatchGroupRebuildReason(
            !_batchGroupsSnapshotValid ? 0
            : _batchGroupsSnapshot.Count > scheduledTasks.Count ? 1
            : 2);

        long swFull = SolverDiagnostics.HotspotStart();
        var groups = _batchGroupsReuse;
        groups.Clear();
        _batchGroupsMfIndex.Clear();   // 2026-10-20 十八刀：分组整表重建 ⇒ 分桶同步重建
        _bucketPoolUsed = 0;
        // ── 2026-10-20 二十一刀：**连续同批键免哈希**（判定结果逐字不变）──
        //   20 次定位实测：整表重建 **3,602 次 × 1,072 µs**，单次 = 22,296 次「字符串哈希 + 字典查找 + 桶追加」
        //   ⇒ 单条约 48 ns，几乎全花在哈希上。
        //   而 `ExecutionBatchDraftKey` 的**全部赋值点都直接透传同一个局部变量**
        //   （`PhaseTwoInitialScheduler.cs:3719/5186/6853`、`PhaseFourLocalRepair.cs:1511/1737`、
        //     `PhaseFiveCompression.cs:852/1433` 均为 `ExecutionBatchDraftKey = <同一个变量>`）
        //   ⇒ 同一批的 Task **共享同一个 string 实例**。
        //   等价性：`ReferenceEquals(key, lastKey)` ⇒ 两串是同一对象 ⇒ 必然同值 ⇒ 落入的桶必然是
        //   `groups[lastKey]`，即上一条任务返回的那个 `lastBucket` ⇒ 直接追加与走字典查找**结果相同**。
        //   引用不等（不同实例但同值）时一律回落 `AddToGroup` 的按值查找 ⇒ 对任意输入保持原语义。
        string? lastKey = null;
        List<FinalTaskDraft>? lastBucket = null;
        foreach (var task in scheduledTasks)
        {
            var key = task.ExecutionBatchDraftKey;
            if (key is not null && lastBucket is not null && ReferenceEquals(key, lastKey))
            {
                lastBucket.Add(task);
                continue;
            }

            lastBucket = AddToGroup(groups, task);
            lastKey = key;
        }

        _batchGroupsSnapshot.Clear();
        _batchGroupsSnapshot.AddRange(scheduledTasks);
        _batchGroupsSnapshotOwner = scheduledTasks;
        _batchGroupsSnapshotValid = true;
        SolverDiagnostics.HotspotEnd(swFull, SolverDiagnostics.Hotspot.BatchGroupFullRebuild);
        return groups;
    }

    /// <summary>
    /// 2026-10-20 二十八刀：**独立**建一份批分组索引 —— 不碰 `_batchGroupsReuse` / `_batchGroupsMfIndex` /
    ///   桶池 / 快照，连 `_batchGroupsMfIndex` 也不建（消费方只在 `ReferenceEquals(groups, _batchGroupsReuse)`
    ///   时才查 mf 分桶，见 `FindMergeableStageBatches`）。
    ///   用于「试排副本」：它的颜色必须与真表隔离，既不能读共享索引，也不能把共享索引改脏。
    /// </summary>
    private static Dictionary<string, List<FinalTaskDraft>> BuildBatchGroupsFresh(
        List<FinalTaskDraft> scheduledTasks)
    {
        var fresh = new Dictionary<string, List<FinalTaskDraft>>(StringComparer.Ordinal);
        foreach (var task in scheduledTasks)
        {
            if (task.ExecutionBatchDraftKey is not string key) continue;
            if (!fresh.TryGetValue(key, out var list))
            {
                list = new List<FinalTaskDraft>();
                fresh[key] = list;
            }

            list.Add(task);
        }

        return fresh;
    }

    /// <summary>
    /// 2026-10-20 十五刀：把一个任务并入批分组（桶 `List` 按序从 `_bucketPool` 复用）。
    /// 只在 `BuildBatchGroupsIndex` 的两条「用缓存」路径上调用，故可安全共用 `_bucketPoolUsed` 游标。
    /// </summary>
    /// <summary>
    /// 2026-10-27 四十四刀：把**副状态**增量追赶到主状态的快照基线（候选并行用）。
    ///
    /// 【前提】调用前必须已把 `_bgTls` 指向 <paramref name="state"/> —— `AddToGroup` 靠 `_bg` 落地，
    ///   不设就会往主状态里写，直接把真表索引改脏。
    ///
    /// 【成本】正常路径只补 `[SyncedTo, 快照长)` 这段 = 上一批之后新排出的 Task，O(增量) ≈ 51 µs/批；
    ///   只有首次/快照变短才整份重建（每进程一次，5,252 µs）。
    ///   ⚠ 与「每批复制一份索引」的区别：复制是 O(桶数 × 批数) = 6,400 万次 `List` 分配，
    ///     这里是 O(新增任务数 × 批数)，量级完全不同。
    ///
    /// 【等价性】副状态的桶内容恒 = 「主快照 `[0, 快照长)` 的全部分组」，
    ///   与主状态在真表上的增量结果逐字相同（同一套 `AddToGroup`、同一插入序）⇒
    ///   `FindMergeableStageBatches` 拿到的桶内容与枚举序与串行时**逐字一致**。
    /// </summary>
    private void SyncBatchGroupStateToRealSnapshot(BatchGroupState state)
    {
        var snapshot = _bgReal.Snapshot;
        var rebuild = !state.SnapshotValid
                      || !ReferenceEquals(state.Snapshot, snapshot)
                      || state.SyncedTo < 0
                      || state.SyncedTo > snapshot.Count;

        if (rebuild)
        {
            state.Reuse.Clear();
            state.MfIndex.Clear();
            state.BucketPoolUsed = 0;
            state.Snapshot = snapshot;
            state.SnapshotValid = true;
            state.SnapshotOwner = _bgReal.SnapshotOwner;
            state.SyncedTo = 0;
            foreach (var seed in snapshot) AddToGroup(state.Reuse, seed);
            state.SyncedTo = snapshot.Count;
            return;
        }

        for (int i = state.SyncedTo; i < snapshot.Count; i++)
        {
            AddToGroup(state.Reuse, snapshot[i]);
        }

        state.SyncedTo = snapshot.Count;
    }

    private List<FinalTaskDraft>? AddToGroup(Dictionary<string, List<FinalTaskDraft>> groups, FinalTaskDraft task)
    {
        // 2026-10-20 二十一刀：返回值 = 该任务落入的桶（批键为 null 时返回 null）。
        //   供「连续同批键」快路径复用桶实例，省掉下一次的字符串哈希 + 字典查找。**不改任何既有行为**。
        if (task.ExecutionBatchDraftKey is not string key) return null;
        if (!groups.TryGetValue(key, out var list))
        {
            // 桶 `List` 复用：按序取用池中实例并 `Clear()`，池不够才新建。
            if (_bucketPoolUsed < _bucketPool.Count)
            {
                list = _bucketPool[_bucketPoolUsed];
                list.Clear();
            }
            else
            {
                list = new List<FinalTaskDraft>();
                _bucketPool.Add(list);
            }

            _bucketPoolUsed++;
            groups[key] = list;

            // 2026-10-20 十八刀：(物料, 工厂) 分桶 —— **只在建组那一刻**登记（批内这些字段恒定，
            //   后续追加不会改变归属）⇒ 桶序恒等于分组创建序 ＝ `groups.Values` 枚举序。
            var mfKey = (task.MaterialId, task.FactoryId);
            if (!_batchGroupsMfIndex.TryGetValue(mfKey, out var mfBucket))
            {
                mfBucket = new List<List<FinalTaskDraft>>();
                _batchGroupsMfIndex[mfKey] = mfBucket;
            }

            mfBucket.Add(list);
        }

        list.Add(task);
        return list;
    }

    /// <summary>
    /// 2026-10-20 二十八刀：开一个**试排覆盖层** —— 允许试排代码把「副本尾巴」临时并进共享批分组索引，
    ///   本候选跑完立刻回滚（见 <see cref="RollbackBatchGroupsOverlay"/>）。
    ///   嵌套/重入：`SelectBestBatchPlan` 每个候选各开一次，开之前必须已回滚干净。
    /// </summary>
    private void BeginBatchGroupsOverlay()
    {
        _batchGroupsOverlayCounts ??= new Dictionary<string, int>(StringComparer.Ordinal);
        _batchGroupsOverlayCreated ??= new List<(string Key, (int MaterialId, int FactoryId) MfKey)>();
        _batchGroupsOverlayCounts.Clear();
        _batchGroupsOverlayCreated.Clear();
        // 2026-10-27 三十三刀：新会话 ⇒ 上一次并进去的范围作废（桶已随上次回滚还原）。
        _batchGroupsOverlayAppendedTo = -1;
        _batchGroupsOverlayTailRefs?.Clear();
        _batchGroupsOverlayActive = true;
    }

    /// <summary>
    /// 2026-10-20 二十八刀：把 `tasks[from..]` 临时并进共享批分组索引（覆盖层内，不扩快照）。
    ///   已有键 ⇒ 记**追加前的桶长度**（回滚 = 截回该长度）；新键 ⇒ 记进「覆盖层新建键」表
    ///   （回滚 = 整键删除，连 `(物料,工厂)` 分桶一起摘）。
    /// </summary>
    private void AppendBatchGroupsOverlayTail(List<FinalTaskDraft> tasks, int from)
    {
        var counts = _batchGroupsOverlayCounts!;
        var created = _batchGroupsOverlayCreated!;
        // 2026-10-27 三十三刀：`_batchGroupsOverlayTailRefs[i]` 恒对应 `tasks[快照长度 + i]`
        //   ⇒ 增量追加时从尾部续写即可；整条重并前 `RestoreBatchGroupsOverlay` 已清空，长度自然对齐。
        var refs = _batchGroupsOverlayTailRefs ??= new List<FinalTaskDraft>();
        for (int i = from; i < tasks.Count; i++)
        {
            var task = tasks[i];
            refs.Add(task);
            if (task.ExecutionBatchDraftKey is not string key) continue;

            if (!_batchGroupsReuse.TryGetValue(key, out var bucket))
            {
                AddToGroup(_batchGroupsReuse, task);
                created.Add((key, (task.MaterialId, task.FactoryId)));
                continue;
            }

            if (!counts.ContainsKey(key)) counts[key] = bucket.Count;
            bucket.Add(task);
        }

        // 2026-10-27 三十三刀：登记「本会话已并到的右边界」—— 下一次同批循环进来时据此只并增量。
        _batchGroupsOverlayAppendedTo = tasks.Count;
    }

    /// <summary>
    /// 2026-10-20 二十八刀：覆盖层回滚 —— 共享索引恢复到「只镜像真表」。
    ///   ① 现有桶截回覆盖层开始前的长度（覆盖层只会往**桶尾**追加 ⇒ 截尾即精确还原桶序）；
    ///   ② 覆盖层新建的键整键删除，并把该桶从 `(物料,工厂)` 分桶里摘掉（摘空就连 mf 键一起删）。
    ///   任何一步核对不上（桶短了 / 键不见了）⇒ 置 `_batchGroupsSnapshotValid = false`，
    ///   下一次走整表重建，**只会退回旧行为，不会留下错误分组**。
    /// </summary>
    private void RollbackBatchGroupsOverlay()
    {
        if (!_batchGroupsOverlayActive) return;
        _batchGroupsOverlayActive = false;
        RestoreBatchGroupsOverlay();
    }

    /// <summary>
    /// 2026-10-20 二十八刀：把覆盖层**已经并进去的尾巴退掉**（覆盖层保持开启）。
    ///   同一次 `RunBatchPlan` 里逐批各建一次分组索引 ⇒ 每次重并之前必须先退掉上一批那份。
    /// </summary>
    private void RestoreBatchGroupsOverlay()
    {
        // 2026-10-27 覆盖层拆解探针：本步骤理论上 O(覆盖层键数)，量出键数才能判断 2,301 µs/次 是否合理。纯观测。
        SolverDiagnostics.CountBatchGroupOverlayRestoreShape(
            (_batchGroupsOverlayCounts?.Count ?? 0) + (_batchGroupsOverlayCreated?.Count ?? 0));

        if (_batchGroupsOverlayCounts is { Count: > 0 } counts)
        {
            foreach (var kv in counts)
            {
                if (!_batchGroupsReuse.TryGetValue(kv.Key, out var bucket) || bucket.Count < kv.Value)
                {
                    _batchGroupsSnapshotValid = false;
                    continue;
                }

                if (bucket.Count > kv.Value) bucket.RemoveRange(kv.Value, bucket.Count - kv.Value);
            }

            counts.Clear();
        }

        if (_batchGroupsOverlayCreated is { Count: > 0 } created)
        {
            foreach (var (key, mfKey) in created)
            {
                if (!_batchGroupsReuse.TryGetValue(key, out var bucket))
                {
                    _batchGroupsSnapshotValid = false;
                    continue;
                }

                _batchGroupsReuse.Remove(key);
                if (!_batchGroupsMfIndex.TryGetValue(mfKey, out var mfBucket)) continue;

                for (int i = mfBucket.Count - 1; i >= 0; i--)
                {
                    if (!ReferenceEquals(mfBucket[i], bucket)) continue;
                    mfBucket.RemoveAt(i);
                    break;
                }

                if (mfBucket.Count == 0) _batchGroupsMfIndex.Remove(mfKey);
            }

            created.Clear();
        }

        // 2026-10-27 三十三刀：桶已还原到「只镜像真表」⇒ 已并范围与逐引用副本一并作废，
        //   下一次 `AppendBatchGroupsOverlayTail` 必然从 `_batchGroupsSnapshot.Count` 整条重并。
        _batchGroupsOverlayTailRefs?.Clear();
        _batchGroupsOverlayAppendedTo = -1;
    }

    /// <summary>
    /// 2026-10-27 三十三刀：逐**引用**比较 `tasks[from + i]` 与 `refs[i]`（`refs.Count` 条全比）。
    ///   用途：复用上一次覆盖层之前，证明「那段已经并进去的尾巴确实没被改写」。
    ///   调用方负责保证 `tasks.Count >= from + refs.Count`。纯读、不分配。
    /// </summary>
    private static bool IsRegionSameReferences(List<FinalTaskDraft> tasks, int from, List<FinalTaskDraft> refs)
    {
        var t = CollectionsMarshal.AsSpan(tasks).Slice(from, refs.Count);
        return SameReferences(t, CollectionsMarshal.AsSpan(refs));
    }

    // ── 2026-10-27 四十刀（**已整块撤销**）：曾在此放「整表拷贝的分段并发版」`CloneTaskTable` ──
    //   撤销理由（PV190 run21 实测反证）：每次只搬 2.3 MB（≈100 µs），并行区间比 `Parallel.For`
    //   的调度开销大不了多少；199,417 次 × 16 线程 = 320 万次线程唤醒，还要跟 `MergeFindTasks`
    //   的 20 段抢同样 20 个逻辑核 ⇒ 线程数 49→59，互相拖慢。
    //   读数：`CloneTaskList` 186.3→250.3 µs/次、`CloneOccupancy` 226.6→282.8、`TrialPrep` 236→297、
    //   `p2_done` 18,843→17,609，同时**总 CPU 涨 20%**（832 s→999 s）⇒ 是挤爆不是机器慢。
    //   **通则：拷贝本身已接近单核内存带宽时，并行只摊走了调度开销。别再试这个方向。**

    /// <summary>
    /// 2026-10-20 十五刀：逐**引用**比较两张任务表的前 `snapshot.Count` 个元素。
    /// 调用方已保证 `snapshot.Count &lt;= current.Count`。
    /// 2026-10-27 三十八刀：改走**向量化**整段比（见 <see cref="SameReferences"/>）。
    /// </summary>
    private static bool IsPrefixSameReferences(
        List<FinalTaskDraft> snapshot,
        List<FinalTaskDraft> current)
        => SameReferences(
            CollectionsMarshal.AsSpan(snapshot),
            CollectionsMarshal.AsSpan(current).Slice(0, snapshot.Count));

    /// <summary>
    /// 2026-10-27 三十八刀：**逐引用相等**的向量化实现（两段长度必须相同）。
    ///
    /// 【为什么】`IsPrefixSameReferences` 是全表 O(N) 顺序扫，PV190 实测
    ///   `BatchGroupIncremental` **104,006 次 × 424 µs = 44,098 ms ≈ Phase2 墙钟 11%**，
    ///   而表长已到 25 万 ⇒ 每次都是「25 万次带分支的单元素比较」。
    /// 【为什么等价】托管引用在 64 位下就是一个指针值，`ReferenceEquals(a, b)` 成立 ⇔ 两者指针逐位相同；
    ///   故把两段引用视图**按位**当成 `nint` 序列比较，结果与逐元素 `ReferenceEquals` **完全一致**
    ///   （含 `null`：`null` 引用即 0，与 0 相等）。不分配、不改变任何被比较对象。
    /// 【为什么快】`Span&lt;nint&gt;.SequenceEqual` 走 `SpanHelpers` 的向量化路径（一次比 16/32 字节），
    ///   而 `Span&lt;引用类型&gt;` 的 `SequenceEqual` / 手写 `ReferenceEquals` 循环**不能**向量化。
    /// </summary>
    /// <summary>
    /// 2026-11-06 P2-A：判断「外层批方案采纳」能否走**纯追加快路径**
    ///   （0号位《Phase2源码级性能优化明确实施指令 v2.0》§三）。
    ///
    /// <para>【条件】① 胜者表长度 ≥ 旧表长度；② 旧表与胜者表的**前缀逐引用同序**。</para>
    ///
    /// <para>【为什么这两条够】前缀逐引用相同 ⇒ 把胜者的尾巴追加到旧表之后，内容与
    ///   `Clear + AddRange(胜者表)` **逐位相同**（元素身份、次序一致）。任务对象是否被就地改过
    ///   都不影响结论：前缀是同一批对象引用，两边看到的内容一致。</para>
    ///
    /// <para>【不满足时】返回 false，调用方必须走旧的整表替换路径 —— 含「胜者表更短」（真实合批摘除、
    ///   Stage 合批后重排）、「前缀失配」（中间插入/替换）两类。宁可回落，不猜。</para>
    ///
    /// <para>【可见性】`private` → **`internal`**，仅供 `LPS.APS.Tests` 直接断言判定本身；业务语义未变。</para>
    /// </summary>
    internal static bool IsOuterAdoptPureAppend(
        List<FinalTaskDraft> current,
        List<FinalTaskDraft> winner)
    {
        if (!OuterAdoptAppendEnabled) return false;
        if (winner.Count < current.Count) return false;
        return SameReferences(
            CollectionsMarshal.AsSpan(current),
            CollectionsMarshal.AsSpan(winner).Slice(0, current.Count));
    }

    /// <summary>
    /// 2026-11-06 P2-A **回退开关**：环境变量 `APS_P2_OUTER_APPEND=0`（或 `false`）⇒ 关闭纯追加快路径，
    ///   回到整改前的 `Clear + AddRange` 整表替换。默认**开启**。进程内只读一次。
    ///
    /// <para>【为什么要有】0号位 v2.0 §八.5 要求每项优化交付「可回退开关」；
    ///   同一二进制靠开关跑 A/B 也避免了两份 DLL 交叉污染读数。开关判否时走的是与改前**逐字相同**的旧路径
    ///   （含索引对齐调用顺序不变），因此关掉即等于回到 r14057 的行为。</para>
    /// </summary>
    internal static bool OuterAdoptAppendEnabled { get; } = ReadOuterAdoptAppendSwitch();

    /// <summary>
    /// 2026-11-06 **BATCH-02.1 开关（默认关闭）**：把「整批（1 批）」不受经济区间过滤地加入待试排候选。
    ///
    /// <para>【为什么默认关闭】0号位 e31a6fb 指令 Q1 要求「1 批必须能作为可评价候选」，但**实测**：
    ///   直接开启后 11 个既有用例转红。补上「零进展候选不得胜出」这道门后仍余 9 个，其中两类是**实质问题**
    ///   而不只是断言过期：</para>
    /// <list type="number">
    ///   <item>`反证9`（`AllowMerge=true` + 多批需求）：D1 最终**一条 Task 都没有**、"
    ///     两个批键全部消失 ⇒ 1 批方案被走成「并入 D2 的既有批」，正是 `:6850` 注释警告的
    ///     「整批候选把 AllowMerge 场景引向单批合并 ⇒ 批身份被吞」。⇒ **「选 1 批」在本实现里
    ///     事实上等于「允许 Merge」**，与 0号位 Q1「`AllowMerge` 与 `AllowSplit` 是两个独立资格」不符。</item>
    ///   <item>`M_08`（Stage 合批夹具）：直接退化成「只有 2 个执行批」，用例变成空跑。</item>
    /// </list>
    /// <para>⇒ 开关默认**关闭**，等把「1 批独立成批」与「合批」彻底解耦后再默认开启。</para>
    ///
    /// <para>【开关】`APS_BATCH_ONE_BATCH_CANDIDATE=1`（或 `true`）打开；进程内只读一次。</para>
    /// </summary>
    internal static bool OneBatchCandidateEnabled { get; } = ReadOneBatchCandidateSwitch();

    private static bool ReadOneBatchCandidateSwitch()
    {
        var raw = Environment.GetEnvironmentVariable("APS_BATCH_ONE_BATCH_CANDIDATE");
        if (string.IsNullOrWhiteSpace(raw)) return false;
        return raw.Trim() == "1" || string.Equals(raw.Trim(), "true", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ReadOuterAdoptAppendSwitch()
    {
        var raw = Environment.GetEnvironmentVariable("APS_P2_OUTER_APPEND");
        if (string.IsNullOrWhiteSpace(raw)) return true;
        return !(raw.Trim() == "0"
                 || string.Equals(raw.Trim(), "false", StringComparison.OrdinalIgnoreCase));
    }

    private static bool SameReferences(Span<FinalTaskDraft> left, Span<FinalTaskDraft> right)
    {
        if (left.Length != right.Length) return false;
        if (left.Length == 0) return true;

        var l = MemoryMarshal.CreateSpan(
            ref Unsafe.As<FinalTaskDraft, nint>(ref MemoryMarshal.GetReference(left)), left.Length);
        var r = MemoryMarshal.CreateSpan(
            ref Unsafe.As<FinalTaskDraft, nint>(ref MemoryMarshal.GetReference(right)), right.Length);
        return l.SequenceEqual(r);
    }


    /// <summary>
    /// 2026-10-20 二十七刀：批分组索引缓存**采纳前对齐**（快照 + 桶 + (物料,工厂) 分桶）。
    ///
    /// 【为什么】十五刀的增量缓存要求「任务表只追加」。而合批落定后的**采纳**会整表换掉真表：
    ///   `scheduledTasks.Clear(); scheduledTasks.AddRange(winnerState.Tasks)`，而胜者那份表已经
    ///   「摘掉锚点批 + 追加合批链」⇒ 表变短 ⇒ 前缀逐引用比对必然失败 ⇒ 整表重建。
    ///   实测（16k）重建 3,602 次 × 574 µs = **2,069 ms**，触发原因分类 =
    ///   **表变短 2,998 / 前缀失配 603 / 缓存失效 1** ⇒ 主犯就是本处采纳。
    ///   而「新表 = 旧表 − 被摘除 + 尾部追加」这个形状**可以精确搬到桶上**，不必重扫全表。
    ///
    /// 【等价性证明】（字典键序 = 各键在任务表中**首次出现**的次序；桶内次序 = 任务表次序）
    ///   ⓪ 先把「快照落后于旧真表」的尾巴补齐 —— 与 `BuildBatchGroupsIndex` 增量路径逐字相同。
    ///   ① 双指针求「被摘除集合 R」与「尾部追加段 T」：新表其余元素与快照**逐引用同序**。
    ///   ② 从桶里按引用摘掉 R：桶内次序不变；桶被摘空 ⇒ 键从字典删除（删除不改变其余键的插入序）。
    ///   ③ 把 T 逐条 `AddToGroup`：T 的每个元素在新表里都排在任何快照元素之后 ⇒ 追加到桶尾正确；
    ///      新键在 T 里首次出现 ⇒ 建到字典末尾，与全量重建的键序**逐字相同**。
    ///   ④ `_batchGroupsMfIndex` 与字典同步删桶；(物料,工厂) 桶被删空时连 mf 键一起删
    ///      ⇒ 枚举序仍等于分组创建序，`FindMergeableStageBatches` 的扫描次序逐字不变。
    ///   ⑤ 桶池游标不动：被摘空的桶 `List` 留在池里但不被任何键引用，下次整表重建时按序复用 ⇒ 无泄漏。
    ///
    /// 【为什么不会误判】双指针只接受「新表 = 快照 − R + T」：
    ///   · 中间**插入 / 替换**会让被摘元素出现在尾巴里 ⇒ 末尾那条校验（T ∩ R = ∅）直接否掉；
    ///   · `|R| > 64` 一律否掉（形状不是「少量摘除」）。
    ///   任何否掉 / 前提不成立都置 `_batchGroupsSnapshotValid = false` ⇒ 下一次 `BuildBatchGroupsIndex`
    ///   走整表重建，与改前**逐字一致**（只会退回旧行为，不会产出错误分组）。
    ///   ⚠ 全部校验（含「R 是否真在桶里」）都在**任何改动之前**做完 ⇒ 失败路径不会留下半改的缓存。
    /// </summary>
    /// <param name="current">采纳**前**的真表（桶/快照镜像的那张表）。</param>
    /// <param name="next">采纳**后**的内容（胜者试排的任务表）。</param>
    private bool TryReconcileBatchGroupsBeforeReplace(
        List<FinalTaskDraft> current,
        List<FinalTaskDraft> next)
    {
        // 覆盖层开启期间共享索引里混着「只在试排里存在」的 Task ⇒ 一律不对齐（回滚后自然干净）。
        if (_batchGroupsOverlayActive
            || !_batchGroupsSnapshotValid
            || !ReferenceEquals(_batchGroupsSnapshotOwner, current))
        {
            SolverDiagnostics.CountBatchGroupReconcileOutcome(3);
            return false;
        }

        // ⓪ 快照落后于旧真表的尾巴先补齐（与增量路径逐字相同）。前缀不成立 ⇒ 交回整表重建。
        if (_batchGroupsSnapshot.Count > current.Count
            || !IsPrefixSameReferences(_batchGroupsSnapshot, current))
        {
            _batchGroupsSnapshotValid = false;
            SolverDiagnostics.CountBatchGroupReconcileOutcome(3);
            return false;
        }

        for (int i = _batchGroupsSnapshot.Count; i < current.Count; i++)
        {
            AddToGroup(_batchGroupsReuse, current[i]);
            _batchGroupsSnapshot.Add(current[i]);
        }

        // 快路径：新表只是「快照 + 尾巴」（内容没动 / 只追加）⇒ 补尾部即可。
        if (_batchGroupsSnapshot.Count <= next.Count
            && IsPrefixSameReferences(_batchGroupsSnapshot, next))
        {
            for (int i = _batchGroupsSnapshot.Count; i < next.Count; i++)
            {
                AddToGroup(_batchGroupsReuse, next[i]);
            }

            ReplaceBatchGroupsSnapshot(next);
            SolverDiagnostics.CountBatchGroupReconcileOutcome(0);
            return true;
        }

        // ① 双指针：新表 = 快照 − R + T。
        var removed = new List<FinalTaskDraft>(8);
        int a = 0;
        int b = 0;
        while (a < _batchGroupsSnapshot.Count && b < next.Count)
        {
            if (ReferenceEquals(_batchGroupsSnapshot[a], next[b]))
            {
                a++;
                b++;
                continue;
            }

            removed.Add(_batchGroupsSnapshot[a]);
            a++;
            if (removed.Count > 64) break;
        }

        if (removed.Count <= 64)
        {
            while (a < _batchGroupsSnapshot.Count)
            {
                removed.Add(_batchGroupsSnapshot[a]);
                a++;
                if (removed.Count > 64) break;
            }
        }

        if (removed.Count > 64)
        {
            _batchGroupsSnapshotValid = false;
            SolverDiagnostics.CountBatchGroupReconcileOutcome(2);
            return false;
        }

        // 校验一：被摘除的元素不得出现在尾巴里（否则是「中间插入 / 替换」而不是「摘除 + 追加」）。
        for (int t = b; t < next.Count; t++)
        {
            for (int r = 0; r < removed.Count; r++)
            {
                if (!ReferenceEquals(next[t], removed[r])) continue;
                _batchGroupsSnapshotValid = false;
                SolverDiagnostics.CountBatchGroupReconcileOutcome(2);
                return false;
            }
        }

        // 校验二：每个被摘除的元素都必须真在该批键的桶里（写之前验完 ⇒ 失败路径零改动）。
        foreach (var task in removed)
        {
            if (task.ExecutionBatchDraftKey is not string key) continue;
            if (!_batchGroupsReuse.TryGetValue(key, out var bucket))
            {
                _batchGroupsSnapshotValid = false;
                SolverDiagnostics.CountBatchGroupReconcileOutcome(3);
                return false;
            }

            var found = false;
            foreach (var member in bucket)
            {
                if (!ReferenceEquals(member, task)) continue;
                found = true;
                break;
            }

            if (found) continue;

            _batchGroupsSnapshotValid = false;
            SolverDiagnostics.CountBatchGroupReconcileOutcome(3);
            return false;
        }

        // ② 摘除：按引用摘掉；桶被摘空 ⇒ 连同 (物料,工厂) 分桶登记一并删除。
        foreach (var task in removed)
        {
            if (task.ExecutionBatchDraftKey is not string key) continue;
            var bucket = _batchGroupsReuse[key];

            for (int i = bucket.Count - 1; i >= 0; i--)
            {
                if (!ReferenceEquals(bucket[i], task)) continue;
                bucket.RemoveAt(i);
                break;
            }

            if (bucket.Count != 0) continue;

            _batchGroupsReuse.Remove(key);

            var mfKey = (task.MaterialId, task.FactoryId);
            if (!_batchGroupsMfIndex.TryGetValue(mfKey, out var mfBucket)) continue;

            for (int i = mfBucket.Count - 1; i >= 0; i--)
            {
                if (!ReferenceEquals(mfBucket[i], bucket)) continue;
                mfBucket.RemoveAt(i);
                break;
            }

            if (mfBucket.Count == 0) _batchGroupsMfIndex.Remove(mfKey);
        }

        // ③ 追加尾巴。
        for (int i = b; i < next.Count; i++)
        {
            AddToGroup(_batchGroupsReuse, next[i]);
        }

        ReplaceBatchGroupsSnapshot(next);
        SolverDiagnostics.CountBatchGroupReconcileOutcome(1);
        return true;
    }

    /// <summary>2026-10-20 二十七刀：把快照改成 `next` 的内容（逐引用），归属表不变。</summary>
    private void ReplaceBatchGroupsSnapshot(List<FinalTaskDraft> next)
    {
        _batchGroupsSnapshot.Clear();
        _batchGroupsSnapshot.AddRange(next);
    }

    /// <summary>
    /// 2026-10-19：`FinalDraftId` → `scheduledTasks` 下标表。
    ///
    /// ⚠ **2026-10-20 十三刀已撤销本方法**（整段删除）。撤销依据（`正式基准_规模扫描_热点定位`
    ///   resources=32 / FinalTask=22,296 / 2026-10-20）：
    ///     · 建表 **17,774** 次（22,296 条 `Dictionary&lt;string,int&gt;` 插入 ≈ 1.64 ms/次）
    ///     · 真正消费 **3,080** 次（`ComputeDetachPositions` 调用数）
    ///   ⇒ 建 6 倍于用，且「建表」比「扫一遍表」本身更贵；摘除段改回全表扫描后
    ///     `PrepIndex` 里那一半（≈ 14.8 s = ΣPhase 的 20.9%）整段消失，回落开销 ≈ 1.4 s。
    ///   保留此注释仅为记录口径，**不再有对应代码**。
    /// </summary>

    /// <summary>
    /// OWN-P0-02（0号位 2026-10-10《APS_V1_1_20261010.md》§三）：查找可合并的**完整 Stage 执行批**。
    ///
    /// 与 <see cref="FindMergeableTasks"/>（单 Operation 目标 Task）**并列**，不替代它：
    ///   · `operations.Count == 1` ⇒ 走既有单工序 Merge（零回归）；
    ///   · `operations.Count &gt; 1` ⇒ 走本方法（多 Operation Stage 执行批）。
    ///
    /// 合批目标 = **同一个 `ExecutionBatchDraftKey` 下、工序集合与候选 Path 完全一致的完整任务链**。
    /// 筛选口径（与单工序 Merge 逐条对齐，仅把「单个 Task」升维为「整批」）：
    ///   ① 工序集合**完全一致**（数量 + 身份 `(StageCode, OperationCode)`）—— 保证「同 Stage 执行批」语义；
    ///   ② 同 `MaterialId` / `FactoryId`；
    ///   ③ 每个 Task 的 `(RouteCode, PathId)` 必须等于候选 Path 上该工序的真实身份 ⇒ **同一执行批只用一条完整 Path**，
    ///      跨 Path（含两条 Path 同名工序码）在此唯一拦截；
    ///   ④ 批内任一 Task 命中 `LockedTasks` ⇒ 整批排除（既成事实锚点不得被合批改写，M-04）；
    ///   ⑤ 源需求可追溯，且**不是** A/B 连续份额 / `NoSplitMerge`（不拆不合），**且与本需求不是同一条需求**（见上）；
    ///   ⑥ `StartStageCode` / `StartOperationCode` 一致（执行起点兼容）；
    ///   ⑦ 批内数量一致（构造不变式）。
    ///      ⚠ **2026-10-14 S1-01 整改**：原 ⑦ 后半句「两需求合批后数量不突破锚点需求的 Batch Policy `Max`」
    ///        **已删除** —— 经济 Max 是**软目标**，不得作为合批**合法性**判据（0号位《联合代码审核报告 v1.0》
    ///        §4 S1-01，P0 CONFIRMED）。合批与否改由冻结四层目标联合择优（见 `PreferStageMerge`）。
    ///   ⑧ **多批需求的身份把关**（`requireIdentityPreserving`，见下）。
    /// </summary>
    private List<List<FinalTaskDraft>> FindMergeableStageBatches(
        LogicalProductionDemand demand,
        List<OperationNode> operations,
        List<FinalTaskDraft> scheduledTasks,
        ConstraintContext constraints,
        Dictionary<string, LogicalProductionDemand> demandByKey,
        Dictionary<string, List<FinalTaskDraft>>? prebuiltGroups = null,   // 2026-10-19 性能：候选循环外预建的批分组索引
        // ── 2026-10-26 P1-01 ② 补齐：**多批需求的身份把关**（`requireIdentityPreserving`）──
        //   根因（PV190 实测）：`P1-01` 把「拆成多批 ⇒ 永久禁止 Merge」的旧门 `mergeAllowed && !multiBatch`
        //     解禁后，配套的「② 目标侧身份把关」**只落在单工序路径**（`FindMergeableTasks:6768`），
        //     本方法**从未收到这个标志** ⇒ 多批需求的 Stage 擂台照打。
        //   而候选一律出自 `AddToGroup`，其首行 `if (task.ExecutionBatchDraftKey is not string key) return null;`
        //     ⇒ **锚批 100% 带批键**；`TryMergeDemandIntoStageBatch` 又用 `targetKey = targetBatch[0]`
        //     作为重跑批键 ⇒ 合批结果沿用**锚批的**批键，本批身份被吸收。
        //   这正是 `:1702` 契约明文禁止的形态（「合并目标必须是 `ExecutionBatchDraftKey == null` 的 Task」
        //     「目标已属别的执行批则拒绝」「合并结果采用**本批键**」）⇒ 属 P1-01 **② 未落地**，不是新取舍。
        //   代价（**如实登记，不声称零影响**）：此前多批需求确有 12 次 Stage 合批被采纳（PV190 32 分钟窗口、
        //     锚批表 1/2/4 个），它们把本批身份并进了别人的执行批 ⟹ 补齐后这些合批不再发生，
        //     多批需求对每个批回到「独立排程」= P1-01 之前的口径。
        //   性能（PV190，物料 317898）：单条需求 233~389 个批 × 1,408 个锚批 = 32.8~54.8 万次整链重排，
        //     实测**采纳 0 次**（纯空转），补齐后降至「每批 1 次」。
        bool requireIdentityPreserving = false)
    {
        var candidates = new List<List<FinalTaskDraft>>();

        // ── 2026-11-09 M1（0号位《同PI锚批优先排序 v1.0 §2.1》）：同 PI 是普通 C 桶 Stage 真实合批的
        //   **必要业务归属**；无可信 PI 时**不得**凭物料相同猜测 PI 归属 ⇒ 本需求没有合法合批锚批。
        //   独立排程与下发资格不受影响（调用方照常走独立方案）。仅新模式启用；LEGACY 逐字不变。
        if (P2FilterByPi && string.IsNullOrWhiteSpace(demand.ProductionInstructionNo)) return candidates;

        // 候选 Path 的工序身份 → 该工序真实路径身份（供逐 Task 校验 Route/Path）。
        var opByKey = new Dictionary<OperationNodeKey, OperationNode>();
        foreach (var op in operations)
        {
            opByKey[OperationNodeKey.Of(op.StageCode, op.OperationCode)] = op;
        }

        // 按执行批键分区：批键为 null 的 Task 不构成执行批 ⇒ 不能作为 Stage 合批目标。
        // ── 2026-10-19 性能整改：索引**提到候选循环外只建一次** ──
        //   本段把**全量** `scheduledTasks` 重新分组（O(N) 扫描 + 每个批键一个 `List` 分配），而本方法在
        //   **每个 Routing 候选试跑**里都会被调用一次。每候选传进来的 `scheduledTasks` 都是
        //   `new List<FinalTaskDraft>(scheduledTasks)`（`:1401`）—— **内容逐条相同**；且真正的
        //   `scheduledTasks` 在本批候选循环内**不被改写**（所有写都落在 `trialTasks` / `trialOccupancy` /
        //   `trialShares` 上）⇒ 分组结果逐候选**完全一致**（同键、同插入序；`Dictionary` 无删除 ⇒ 枚举序 = 插入序）。
        //   ⇒ 由调用方在候选循环外建一次并透传（`prebuiltGroups`）；传 `null` ⇒ 逐字保留旧行为（其他调用点）。
        //   实测（2026-10-19）：该段 8,764 ms = ΣPhase 的 14.6%（resources=16 / FinalTask=11,124）。
        long swGroupIndex = SolverDiagnostics.HotspotStart();
        // 2026-10-20 十五刀：此处 `scheduledTasks` 是**试排副本**，必须与真实表的索引缓存隔离 ⇒ `useCache:false`。
        var groups = prebuiltGroups ?? BuildBatchGroupsIndex(scheduledTasks, useCache: false);
        SolverDiagnostics.HotspotEnd(swGroupIndex, SolverDiagnostics.Hotspot.BatchGroupIndex);

        // ── 2026-10-20 十八刀：主循环只扫 **(物料, 工厂) 同桶**，不再全量扫 ──
        //   等价性见 `_batchGroupsMfIndex` 声明处：桶序 = 分组创建序 = `groups.Values` 枚举序
        //   ⇒ 命中子序列与原「全扫后过滤」逐条同序 ⇒ `candidates` 内容与次序逐字相同。
        //   只有当传入的正是 `_batchGroupsReuse`（增量缓存那份）时才启用；否则回落全量扫描。
        IEnumerable<List<FinalTaskDraft>> scanSource =
            ReferenceEquals(groups, _batchGroupsReuse)
            && _batchGroupsMfIndex.TryGetValue((demand.MaterialId, demand.FactoryId), out var mfBucket)
                ? mfBucket
                : groups.Values;

        // 2026-10-19 三次定位：登记**这一遍扫了多少个批分组**（与「几个锚批能活下来」无关）。
        SolverDiagnostics.CountMergeScan(
            scanSource is ICollection<List<FinalTaskDraft>> sized ? sized.Count : groups.Count);

        // 2026-10-20 五次定位：主循环耗时（逐候选扫描批分组；纯观测）。
        long swAnchorScan = SolverDiagnostics.HotspotStart();
        foreach (var group in scanSource)
        {
            // ⑧ 多批需求的身份把关：目标必须是**尚未归属任何执行批**的 Task（P1-01 ②，契约 `:1702`）。
            //   现存实现下本判据恒命中（`AddToGroup` 已把批键为 null 的 Task 挡在分组之外 ⇒ `group[0]`
            //   必然带批键），该项**不改变**今天的结果形状 —— 它改变的是「我们靠什么保证」：
            //   从「注释声称不会发生」变成「判据上不可能发生」。若将来载体升级让未归批 Task 也能进组，
            //   本判据自动放行，无需再改。
            if (requireIdentityPreserving && group[0].ExecutionBatchDraftKey is not null) continue;

            // ① 工序集合完全一致（数量 + 身份）。
            if (group.Count != operations.Count) continue;

            var anchorTask = group[0];
            var sourceKey = anchorTask.SourceDraftId;

            // ② 同物料 / 同工厂。
            //
            // ── 2026-10-20 性能（第五刀）：**判据次序重排，语义逐字不变** ──
            //   原次序把这两个 `int` 比较排在「构造本组 `HashSet<OperationNodeKey>` + `SetEquals`」**之后**
            //   ⇒ 每次试排都要为**全部**分组各分配一个 HashSet 并做一遍哈希插入，
            //   而本段实测 **65,175 ms = ΣPhase 的 48.0%**（16k 档：35,548 次试排 × 平均 4,226 组
            //   = 1.5 亿次分组迭代，`平均每次扫描批分组=4,226` 而活下来的锚批只有 **4.9** 个）。
            //   两个 `int` 比较是纯过滤：同物料同工厂的分组极少 ⇒ 提到最前面后，
            //   `HashSet` 只为「可能命中」的分组构造，过滤结果**逐条相同**（都是 `continue`，彼此无依赖）。
            //   ⚠ 只是**判定次序**变化，**判据集合、判据内容、命中结果全部不变**（不是放宽/收紧任何条件）。
            if (anchorTask.MaterialId != demand.MaterialId) continue;
            if (anchorTask.FactoryId != demand.FactoryId) continue;
            // 2026-11-09 M1（同PI廉价预筛）：放在物料/工厂整数判定之后、`groupOps` 哈希构造之前，
            //   避免为跨 PI 候选白建工序集合。`Ordinal` 精确比较，不 Trim、不以物料代替 PI 身份。
            if (P2FilterByPi)
            {
                if (!demandByKey.TryGetValue(sourceKey, out var piCandidate)
                    || !string.Equals(piCandidate.ProductionInstructionNo,
                                      demand.ProductionInstructionNo, StringComparison.Ordinal)) continue;
            }

            // ── 2026-11-24 W5（有界改动，**判据集合与命中结果逐条不变**）──
            //   旧实现：对**每个**同(物料,工厂)分组都 `new HashSet` + 逐 Task 插入 + `SetEquals`。
            //   实测 `merge_anchor_scan` 256,356 ms／447,470 次（PV999507 剖析，占墙钟 8.9%）。
            //   新增的只是**等价前置过滤**：`group.Count == operations.Count` 已成立，
            //   若组内任一 Task 的 (StageCode, OperationCode) 不在候选工序集里，
            //   则 `groupOps` 与 `opByKey.Keys` 的集合必然不等 ⇒ 旧实现也会 `continue`。
            //   ⇒ 命中结果不可能改变；只是绝大多数不匹配的分组不再分配 `HashSet`。
            //   ⚠ 保留原 `SetEquals`：它同时挡住「组内工序键重复」的畸形批
            //      （此时子集成立但集合不等），删除它会**放宽**判据，故不删。
            var maybeSubset = true;
            foreach (var t in group)
            {
                if (!opByKey.ContainsKey(OperationNodeKey.Of(t.StageCode, t.OperationCode)))
                {
                    maybeSubset = false;
                    break;
                }
            }
            if (!maybeSubset) continue;

            var groupOps = new HashSet<OperationNodeKey>();
            foreach (var t in group)
            {
                groupOps.Add(OperationNodeKey.Of(t.StageCode, t.OperationCode));
            }
            if (!groupOps.SetEquals(opByKey.Keys)) continue;

            var matched = true;
            foreach (var t in group)
            {
                // 批内来源必须一致（一条执行批 = 一条需求的份额组合）。
                if (!string.Equals(t.SourceDraftId, sourceKey, StringComparison.Ordinal)) { matched = false; break; }

                // ⑦ 批内数量一致（构造不变式；不一致 ⇒ 不是可合批的完整批）。
                //
                // ── AUD-1-R02（0号位 2026-10-10《APS_V1_2_20261010.md》§4，RISK_UNVERIFIED）**核对结论：V1 不过度拒绝** ──
                //   复审疑点：「Stage 内不同 Operation 的 `PlannedProcessQty` 若真实不同，本处要求批内完全相等，
                //     可能错拒合法批」（实施包 v1.7 `:44`：「各 Operation 的实际剩余/预计加工量可因报工、良率等不同」）。
                //
                //   实测/源码核对（两条）：
                //     ① **1号位 产出的同批 Task 逐工序恒等** —— `CreateTask` / `CreateNonResourceTask` 一律取
                //        `PlannedProcessQty = demand.PlannedProcessQty`、`Quantity = demand.NetOutputQty`；
                //        `TryMergeDemandIntoStageBatch` 重跑完整链 ⇒ 同样均匀。⇒ 由 `FormExecutionBatches` 形成的
                //        批**构造上均匀**，本判据**不可能**拒绝它（对 V1 自身数据是恒真守卫）。
                //     ② 唯一可造成批内不均的路径 = **单工序 Merge 并入已归批目标**（`TryMergeDemandIntoTask`
                //        改写 `Quantity`/`PlannedProcessQty`；`requireIdentityPreserving = multiBatch` ⇒ 单批需求
                //        可命中）。此时本判据把该批**保守排除**为合批目标 —— **不丢需求**（该需求仍独立排程），
                //        也**不改写**既有逐工序量。⇒ 不是「错拒」，是「拒绝改写无法表达的逐工序差异」。
                //
                //   ⇒ **本轮不放宽**：放宽会把既有逐工序量**静默同质化**（重跑只带一个 `PlannedProcessQty`），
                //     比保守不合批更坏。逐工序量要真实保留，需**逐工序数量载体**（1↔2 契约缺口，与 AUD-1-D04 同族）。
                //     已登记为契约项，**不降目标**（不把「放宽后能合批」当作达标）。
                //
                // ── 2026-10-10 V1_3 F-05 更正（0号位《APS_V1_3_20261010.md》§3）──
                //   复审判词：「保留真实逐工序量而不是凭本地等量构造推定本业务可验收。」
                //   ⚠ **上段①不得被读作「本业务可验收」的证据**：
                //     「1号位 产出的批构造上均匀 ⇒ 本判据对 V1 自身数据恒真」是**关于我们本地产物的陈述**，
                //     **不是**「实施包 v1.7 :44『各 Operation 的实际剩余/预计加工量可因报工、良率等不同』
                //     这一业务事实已被满足」的证明。把前者当后者 = 以**本地等量构造**推定**业务可验收**（F-05 所指）。
                //   ⚠ 真实逐工序量在本设计下**无处承载**：`ExecutionBatchDraft` 只有**一个**
                //     `PlannedProcessQty`（需求级），逐工序差异**没有载体** ⇒ 一旦上游喂入真实差异量，
                //     本判据会把**合法批**保守排除 —— 这是**能力缺口**，不是「已通过」。
                //   ⇒ 冻结要求**继续有效**（不降目标、不注销）：逐工序真实量的载体归 **1↔2 契约**
                //     （2号位 装载 / 0号位 若需改契约则改契约），1号位 侧**不宣称**本项业务已达标。
                if (t.Quantity != anchorTask.Quantity || t.PlannedProcessQty != anchorTask.PlannedProcessQty)
                {
                    matched = false; break;
                }

                var opKey = OperationNodeKey.Of(t.StageCode, t.OperationCode);
                if (!opByKey.TryGetValue(opKey, out var op)) { matched = false; break; }

                // ③ 真实完整 Path 一致（RouteCode + PathId）。
                if (!string.Equals(t.RouteCode ?? string.Empty, op.RouteCode ?? string.Empty, StringComparison.Ordinal))
                {
                    matched = false; break;
                }
                if (t.PathId != op.PathId) { matched = false; break; }

                // ④ 锁定 Task（Execution / Firm / Frozen / Manual）⇒ 整批排除。
                if (constraints.LockedTasks.ContainsKey(
                        (t.SourceDraftId, t.StageCode ?? string.Empty, t.OperationCode ?? string.Empty)))
                {
                    matched = false; break;
                }
            }
            if (!matched) continue;

            // ⑤ 源需求可追溯 + 非 A/B 连续份额 + **另一条需求**。
            if (!demandByKey.TryGetValue(sourceKey, out var anchorDemand)) continue;
            if (anchorDemand.IsContinuation || anchorDemand.NoSplitMerge) continue;
            if (string.Equals(anchorDemand.LogicalDemandKey, demand.LogicalDemandKey, StringComparison.Ordinal)) continue;

            // ⑥ 执行起点兼容。
            if (!string.Equals(demand.StartStageCode, anchorDemand.StartStageCode, StringComparison.Ordinal)) continue;
            if (!string.Equals(demand.StartOperationCode, anchorDemand.StartOperationCode, StringComparison.Ordinal)) continue;

            // ⑦ ── 2026-10-14 S1-01 整改：**删除「合批后数量不得突破经济 Max」这条硬拒绝** ──
            //   依据：0号位《APS V1｜1～5号位联合代码审核报告 v1.0》§4 **S1-01（P0 CONFIRMED）** 逐字：
            //     「……**合批资格亦用经济Max硬拒绝**……**最小整改**：……在硬PI闸和**合批合法性闸排除经济Max**；
            //      软Max仅进入有界候选评分。反例：PI剩1000、Stage新增合法400、经济Max30/600，
            //      若允许拆合且资源合法，**不能只因经济Max得出PI超限**。」
            //   旧实现（已删）：`combinedQty > anchorPolicy.MaxExecutionBatchQty ⇒ continue` ——
            //     把**经济**（软）单批偏好当成合批的**硬**资格 ⇒ 合法合批被静默排除。
            //   ⇒ 现行口径：合批**合法性**只由下述硬判据决定（工序集合一致 / 同物料同工厂 / 同一条真实
            //     Path / 未锁定 / 源需求可追溯且非 A/B 连续份额 / 非同一需求 / 执行起点兼容）；
            //     合批与否由**冻结四层目标 + 经济软偏离**联合择优（`PreferStageMerge`：可行 → 履约 →
            //     交期(受 Direction 控制) → Setup → **④.5 经济软偏离(R-2)**；判平取独立排程）。
            //   ✅ **2026-10-14 残留已闭环**（0号位《正式回复 v2.0》§二 S1-01 ④ 明确「不批准……移出本轮」）：
            //     合批候选侧的经济软偏离项**已实现** —— 见 `PreferStageMerge` ④.5 与 `EconomicDeviationForQty`；
            //     数量口径与 `TryMergeDemandIntoStageBatch` 的 `combinedNet` **同源**。
            //     0号位 判词「软Max仅进入**有界候选评分**」现**两侧均成立**（拆批侧 `CompareBatchPlans` +
            //     合批侧 `PreferStageMerge` ④.5，同一助手同口径）。⇒ 经济 Max **不再是**「既非硬、亦未入软」的真空档。
            //     鉴别性证据：`StageBatchMergeTests.M_11_*`（④.5 落点前后结果可分辨）。

            candidates.Add(group);
        }
        SolverDiagnostics.HotspotEnd(swAnchorScan, SolverDiagnostics.Hotspot.MergeAnchorScan);

        return candidates;
    }

    /// <summary>
    /// 第4轮Merge修复：尝试将Demand合并到已有Task
    /// 检查Resource能力是否允许、交期是否被破坏
    /// 返回合并后的新Task，失败时返回null
    /// </summary>
    // 2026-11-07：`private` → `internal`，仅供 LPS.APS.Tests 直调，验证「同目标重复合并必须被拒 / 份额数量闭合」
    internal FinalTaskDraft? TryMergeDemandIntoTask(
        LogicalProductionDemand demand,
        FinalTaskDraft targetTask,
        RoutingGraph routingGraph,
        ConstraintContext constraints,
        Dictionary<int, List<TimeWindow>> resourceOccupancy,
        Dictionary<string, List<(string DemandKey, decimal ShareQty)>> allocationTaskShare,
        DateTime planningEnd,
        Dictionary<string, LogicalProductionDemand>? demandByKey = null,
        string? batchDraftKey = null,   // P1-01：目标 Task 未归批时，合并结果**采用本批键**（批身份不丢）
        Dictionary<int, List<TimeWindow>>? occupancyPristine = null,   // 2026-10-08 COW：写占用表前脱钩
        // ── 2026-11-10 A3 / R06（0号位《Batch_Code_Review_and_Action_Plan v1.0》§4-A3）──
        //   物料可用时间口径（与正排/倒排同一个 `GetMaterialEarliestTime`）。
        //   缺省时用 `targetTask.PlannedStartTime` 当 planningStart、`DateTime.MinValue` 当动态下界
        //   ⇒ 无物料约束的调用方（含全部单测夹具）比较恒不成立，行为与补丁前逐字相同。
        DateTime? planningStart = null,
        DateTime? dynamicMaterialFloor = null)
    {
        // 计算合并后的总数量
        var mergedQty = targetTask.PlannedProcessQty + demand.PlannedProcessQty;

        // ── 0号位 v1.7 Q3（2026-11-19）：**先合法合批、后对合批总量向上圆整一次** ──
        //   逐字口径：「不得在合批前逐需求圆整，也不得在合批后逐子批分别圆整」；
        //   例 N-04：14.4 + 14.4 = 28.8 ⇒ **29**（逐需求各 15 会得 30 —— 禁止）。
        //   原始量取源（优先级固定，全部是我方已有载体，不新增字段）：
        //     ① 本批原始净量登记表 `RawBatchNetByExecutionBatchKey`（Phase2 批形成时写入，值未被圆整改写）；
        //     ② 目标既有份额血缘（`allocationTaskShare`，合批时记录的正是**原始**需求量）；
        //     ③ 回落 `targetTask.Quantity`（无登记/无血缘：整数需求、A/B、测试夹具 ⇒ 与旧实现同值）。
        var incomingBatchKey = batchDraftKey ?? ExecutionBatchKey(demand.LogicalDemandKey);
        var rawIncoming = constraints.RawBatchNetByExecutionBatchKey.TryGetValue(incomingBatchKey, out var rawIn)
            ? rawIn
            : demand.NetOutputQty;
        decimal rawTarget = targetTask.Quantity;
        if (targetTask.ExecutionBatchDraftKey is { } targetEbKey
            && constraints.RawBatchNetByExecutionBatchKey.TryGetValue(targetEbKey, out var rawAnchorBatch))
        {
            // 目标 = 锚点批原始净量（本批自己的 Q_raw，已在批形成时登记、不被圆整改写）
            //      + 此前已并入成员的原始净量（份额血缘里记的正是原始量）
            //   ⚠ 不能直接把 `targetTask.Quantity` 当原始量：第二类的 Quantity 已是 ceil(Q_raw)。
            var absorbedRaw = allocationTaskShare.TryGetValue(targetTask.FinalDraftId, out var targetShares)
                              && targetShares.Count > 0
                ? targetShares.Sum(s => s.ShareQty)
                : 0m;
            rawTarget = rawAnchorBatch + absorbedRaw;
        }

        // A/B（续作或目标带 ContinuationKey）**不套新成批圆整**，保持冻结事实原值（含 13.5 等历史小数）。
        var roundingEligible = !demand.IsContinuation && targetTask.ContinuationKey is null;
        var mergedQuantity = MergeExecutionQuantity(
            targetTask.Quantity, demand.NetOutputQty, rawTarget, rawIncoming, roundingEligible);

        // ── 0号位 v1.7 N-11（2026-11-19）：投入侧按**实际执行量**重算，允许小数 ──
        //   合批执行量 = ceil(组原始合计) ≥ 原始合计 ⇒ 投入量需按同一比例放大（良率放大是线性的）。
        //   否则「执行 29 件、却只投 28.8 件的料」——与 N-11「投入侧按真实实际执行量计算」直接冲突。
        var rawGroupQty = rawTarget + rawIncoming;
        if (roundingEligible && rawGroupQty > 0m && mergedQuantity != rawGroupQty)
        {
            mergedQty = mergedQty * mergedQuantity / rawGroupQty;
        }

        // 获取Operation信息
        // 0号位 2026-09-29 裁决 §5.3：节点身份 = (StageCode, OperationCode)。
        // FinalTaskDraft 侧两字段均已在建 Task 时落值（:1352/:1393 `StageCode = operation.StageCode ?? string.Empty`），
        // 与 OperationNodeKey.Of 的 null→Empty 归一化一致，可安全回查。
        if (!routingGraph.Operations.TryGetValue(
                OperationNodeKey.Of(targetTask.StageCode, targetTask.OperationCode), out var operation))
        {
            return null; // Operation不存在，无法合并
        }

        // 非资源工序 Task（OperationPlanningMode=UNCONSTRAINED/WAIT_ONLY，ResourceId=null，0号位 2026-09-22 裁决）
        // 不占资源、无产能系数可查，无法参与「基于资源占用窗」的合并 → 直接放弃合并，语义上等价于原来就匹配不到资源窗。
        if (targetTask.ResourceId is not int targetResourceId)
        {
            return null;
        }

        // 计算合并后的Duration
        // 第5轮修复：CapacityFactor缺失或非法时不能继续
        var capacityFactor = GetCapacityFactor(demand.MaterialId, operation, targetResourceId, constraints);
        if (capacityFactor == null || capacityFactor <= 0)
        {
            return null; // CapacityFactor缺失/非法，无法计算合并后Duration
        }
        var mergedDuration = operation.StandardDuration * mergedQty / capacityFactor.Value;
        var newDuration = TimeSpan.FromMinutes((double)mergedDuration);

        // 计算新的结束时间
        var newEndTime = targetTask.PlannedStartTime + newDuration;

        // ── OWN-P0-01（0号位 2026-10-10《APS_V1_1_20261010.md》§三）：**取消 `planningEnd` 作为合批硬上界** ──
        //   复审判词（本号位核对：**成立**）：滚动 90 天是**需求进入本轮求解的范围**，
        //   **不是资源时间终点**（0号位 2026-09-12 裁决；同一 Solver 的 `FindForwardSlot` 已按此实现 ——
        //   `:2430-2432`「PlanningEnd 不是硬上界，正排只受资源日历窗约束」）。
        //   旧实现此处 `if (newEndTime > planningEnd) return null;` 会在**合批可行性判断**阶段，
        //   拒绝一个在真实维护日历上合法、只是落在 90 天之后的合批 ⇒ 与同一 Solver 的时间口径直接冲突
        //   （复审原话：「不是优化偏好，而是错误的可行性判断」）。
        //   现改为：用**真实资源日历窗**判定延长后的占用是否仍有合法承载。
        //   · 占用起点含 Setup（与 `AddOccupancyWindow` / `FindForwardSlot` 同口径）；
        //   · 语义与 `FindForwardSlot` 一致：**单个 Task 必须整体落在某一个日历窗内**（不得跨窗跨越非工作时间）；
        //   · 资源占用冲突由下方既有检查（`:3478-3495`）负责；
        //   · 交期只作**择优目标**（见下方 P0-04 段），**不作硬截止** —— 延期是正式排程结果。
        //   `planningEnd` 参数保留仅为签名一致（与 `FindForwardSlot` 同一约定），不再作为末期硬边界。
        var mergedOccStart = targetTask.PlannedStartTime - TimeSpan.FromMinutes((double)targetTask.SetupTime);
        if (!IsWithinCalendar(new TimeWindow(mergedOccStart, newEndTime), targetResourceId, constraints))
        {
            return null; // 延长后超出**真实资源日历窗**（无合法承载），无法合并
        }

        // ── A3 / R06（0号位 2026-11-10《Batch_Code_Review_and_Action_Plan v1.0》§4-A3）──
        //   **合并保留 target 的 `PlannedStartTime`** ⇒ 若本条需求的物料要到更晚才可用，
        //   这次合并就把它**提前消费**了（资源在物料到货之前就开始加工）。
        //   口径与独立排程完全一致：同一个 `GetMaterialEarliestTime`（Quantity-Time 分段累计
        //   ＋ 跨物料子件完成下界 `dynamicMaterialFloor`），数量取 `NetOutputQty` ——
        //   与 `:4350`（倒排）、`:4593`（正排）两处调用点同参同序。
        //   ⚠ 只在载荷真的带物料约束（或动态下界）时才可能拒绝；否则该函数回落到
        //     `planningStart`，而下面比较的是 `target.PlannedStartTime < planningStart`，
        //     缺省情形下 planningStart 就取 target 起点 ⇒ 恒不成立 ⇒ 既有调用点零影响。
        var mergePlanningStart = planningStart ?? targetTask.PlannedStartTime;
        var materialEarliest = GetMaterialEarliestTime(
            demand.AllocationSequence,
            demand.NetOutputQty,
            constraints,
            mergePlanningStart,
            dynamicMaterialFloor ?? DateTime.MinValue,
            out _);
        if (targetTask.PlannedStartTime < materialEarliest)
        {
            // 锚批起点早于本条需求的最早可用物料时刻 ⇒ 合并会把未到物料提前投入。
            return null;
        }

        // ── P0-04（0号位 2026-10-07 (5).md）：Merge 必须校验**交期不被破坏** ──
        //   旧实现只查 PlanningEnd + 资源后续冲突，**未查新 Demand 的有效交期，也未查被合并 Task
        //   已有份额的交期是否因延长而恶化**。合批会延长 Task 的 PlannedEndTime ⇒ 必须验证：
        //   ① 本 Demand：newEndTime 不得越过 `RequiredAvailableTime`（有效交期）；
        //   ② target 已服务的**全部既有份额**（血缘在 allocationTaskShare，另加 SourceDraftId 兜底）：
        //      目标 Task 原完成时间已合规，但延长后若越过任一既有份额的交期 ⇒ 该份额被推违约 ⇒ 放弃合并。
        // ── 2026-11-10 R05（0号位《Batch_Code_Review_and_Action_Plan v1.0》§3-R05）──
        //   核实结论：**确实是两套判据**。原实现这里用裸 `RequiredAvailableTime`，
        //   而多 Op 排序（`PiStageAnchorPriority`）、Phase3 诊断、Phase5 压缩、查询侧
        //   全部用 `EffectiveDueJudgementBound` —— 客户 DATE 交期按**当日整天**算按期
        //   （0号位 2026-10-31 v3.0:18「最终完成 < 次日00:00」）。
        //   两套并存时，一条 DATE 交期 11-20 的需求：Phase3 判「按期」，合并侧却要求
        //   11-20 00:00 前完成 ⇒ **同一笔延期在合并路径上被多判一次**。
        //   ⇒ 统一到 `EffectiveDueJudgementBound`（纯放宽、不放行任何跨 PI/跨 Path 合并）。
        var demandDueBound = constraints.EffectiveDueJudgementBound(demand);
        if (demandDueBound != DateTime.MaxValue && newEndTime > demandDueBound)
        {
            return null;
        }

        if (demandByKey is not null)
        {
            var targetDue = DateTime.MaxValue;
            void WidenDue(string demandKey)
            {
                // R05：既有份额的交期同样走 `EffectiveDueJudgementBound`（与上面本需求同一口径，
                //   也与 Phase3/Phase5/查询侧一致）——否则同一个 Task 里「本需求」和「历史成员」
                //   会用两种交期判据，客户 DATE 交期上更紧的那一侧会把合法合并误杀。
                if (demandByKey.TryGetValue(demandKey, out var d))
                {
                    var memberBound = constraints.EffectiveDueJudgementBound(d);
                    if (memberBound < targetDue) targetDue = memberBound;
                }
            }

            WidenDue(targetTask.SourceDraftId);
            if (allocationTaskShare.TryGetValue(targetTask.FinalDraftId, out var existingShares))
            {
                foreach (var (shareDemandKey, _) in existingShares)
                {
                    WidenDue(shareDemandKey);
                }
            }

            if (targetDue != DateTime.MaxValue && newEndTime > targetDue)
            {
                return null; // 延长后使既有份额交期恶化，无法合并
            }
        }

        // ── 2026-10-28（PV190 硬校验失败真因）：合批不得把**已排好的父件**顶穿 ──
        //   父件排程时用的是目标需求**当时**登记的完工时间（`demandCompletion`）；合批一旦把目标 Task 的
        //   End 推后，父件不会自动后移（本阶段没有回推机制）⇒ `下游.start < 上游.end + lag`，
        //   Phase5 硬校验直接判整域作废（PV190 实测：下游 190_14379/M201 13:38:38 早于
        //   上游 190_14380/M102 13:42:23；该 Task 正是合批目标 —— 需求只 38 个，Task 是 54 个）。
        //   判据只读 `DemandEarliestStart`（外层**落定后**才写），候选试排期间不会写它 ⇒ 隔离不破。
        //   父件尚未落定的情形不在此拦：那条路由外层「按合并后 End 登记 demandCompletion」兜住。
        if (constraints.DemandEarliestStart.Count > 0
            && constraints.CrossMaterialChildToParents.TryGetValue(targetTask.SourceDraftId, out var parentKeys))
        {
            foreach (var parentKey in parentKeys)
            {
                if (!constraints.DemandEarliestStart.TryGetValue(parentKey, out var parentEarliestStart))
                {
                    continue;
                }

                var lagMinutes = constraints.CrossMaterialLagMinutes.TryGetValue(
                    (parentKey, targetTask.SourceDraftId), out var lag) ? lag : 0m;
                if (newEndTime.AddMinutes((double)lagMinutes) > parentEarliestStart)
                {
                    // 延长会把已发布的父件起点顶穿 ⇒ 放弃这次合批（父件不动；本需求转正常排程）。
                    return null;
                }
            }
        }

        // 第5轮修复：检查延长Task后是否与同资源的后续Task冲突
        // item1 接线（阶段二）顺手修复：自身占用窗起点 = PlannedStartTime - SetupTime。
        // 原比较用 PlannedStartTime 直接比 window.Start，漏了 Setup 偏移——规则 Setup>0 时自身窗
        // 永远匹配不上、被当成"其它Task冲突"，Merge 必被误拒。
        var targetOccStart = targetTask.PlannedStartTime - TimeSpan.FromMinutes((double)targetTask.SetupTime);
        if (resourceOccupancy.ContainsKey(targetResourceId))
        {
            var occupancies = resourceOccupancy[targetResourceId];
            foreach (var window in occupancies)
            {
                // 跳过当前Task自己的占用窗口
                if (window.Start == targetOccStart && window.End == targetTask.PlannedEndTime)
                {
                    continue;
                }

                // 检查延长后的结束时间是否侵入其他占用窗口
                if (newEndTime > window.Start && targetTask.PlannedStartTime < window.End)
                {
                    return null; // 延长后与资源上其他Task冲突，无法合并
                }
            }
        }

        // 创建合并后的新Task（因为FinalTaskDraft属性是init-only，不能修改已有对象）
        // AUD-1-002：执行批身份（跨 Stage 工序链）与 **Stage 执行批身份**（Stage 内 MES 批）分开 —— 见 StageExecutionBatchKey 注释。
        //   本条路径只处理**同一 Stage、同一 Operation** 的 Task 合并（`FindMergeableTasks` 按 StageCode+OperationCode 匹配），
        //   故 Stage 身份沿用目标即可；目标无 Stage 键（历史/未归组）时按合并后执行批键 + 本 Stage 派生。
        var mergedExecutionBatchKey = targetTask.ExecutionBatchDraftKey ?? batchDraftKey;
        var mergedStageBatchKey = targetTask.StageExecutionBatchDraftKey
            ?? (mergedExecutionBatchKey is not null && ProducesStageExecutionBatchKey(demand)
                ? StageExecutionBatchKey(mergedExecutionBatchKey, targetTask.StageCode)
                : null);

        var mergedTask = new FinalTaskDraft
        {
            FinalDraftId = targetTask.FinalDraftId, // 保持相同的DraftId
            SourceDraftId = targetTask.SourceDraftId,
            MaterialId = targetTask.MaterialId,
            FactoryId = targetTask.FactoryId,
            StageCode = targetTask.StageCode,
            OperationCode = targetTask.OperationCode,
            TaskType = targetTask.TaskType,
            ResourceId = targetTask.ResourceId,
            ResourceCode = targetTask.ResourceCode,
            RouteCode = targetTask.RouteCode,
            PathId = targetTask.PathId,
            Quantity = mergedQuantity, // 合并数量（0号位 v1.7：按**组原始合计**一次 ceil，不是逐需求各取整）
            PlannedProcessQty = mergedQty, // 合并加工数量
            UOM = targetTask.UOM,
            PlannedStartTime = targetTask.PlannedStartTime,
            PlannedEndTime = newEndTime, // 新的结束时间
            // Duration-1（合批）：按**合并后**数量算的 mergedDuration（本方法内 `StandardDuration × mergedQty ÷ CapacityFactor`）；
            //   与下方 `PlannedProcessQty = mergedQty` 同一乘数，两者必须一起走，否则本字段与新数量脱钩。
            EffectiveProcessMinutes = mergedDuration,
            SetupTime = targetTask.SetupTime,
            SetupSource = targetTask.SetupSource,   // SetupSource 填充：合并保留 target 来源（2号位 原样落库）
            Priority = targetTask.Priority,
            IsVirtual = targetTask.IsVirtual,
            // 合批：保留 target 批身份（同 Key ⇒ 同 Path 不变量天然成立 —— RouteCode/PathId 亦取自 target）。
            // 被吸收 Demand 的血缘不丢：见下方 allocationTaskShare 追加记录。
            // Merge 仅适用于非连续份额（FindMergeableTasks 已排除 IsContinuation）⇒ ContinuationKey 恒 null。
            ContinuationKey = targetTask.ContinuationKey,
            // P1-01：目标未归批 ⇒ 合并结果采用**本批键**（执行批身份不丢）；目标已归批 ⇒ 沿用目标键
            //   （`FindMergeableTasks` 在 requireIdentityPreserving 下已把「已归批目标」挡掉）。
            ExecutionBatchDraftKey = mergedExecutionBatchKey,
            // AUD-1-002：Stage 内 MES 执行批身份（与上面的跨 Stage 链键**不是同一字段**）。
            StageExecutionBatchDraftKey = mergedStageBatchKey,
            StageExecutionBatchQty = mergedStageBatchKey is null
                ? null
                : mergedQuantity
        };

        // 找到targetTask在scheduledTasks中的索引，替换为mergedTask
        // 注意：这里需要外部传入scheduledTasks的引用并支持修改
        // 简化处理：直接修改字段（需要调整方法签名）

        // 第6轮Merge修复：记录AllocationTaskShare时保留原Task的历史Demand
        // 原Task可能已经服务于其他Demand，不能覆盖
        // ── 2026-10-19 写时复制（`CloneShares` 改浅拷后**必须**换新表，不得原地 `Add`）──
        //   份额表在候选试排隔离副本上与父表**共享未写条目的 list 对象**（见 `CloneShares` 注释）；
        //   若此处原地 `Add`，会把份额写进父表 ⇒ 隔离失效。改为「复制 + 追加 + 换槽位」，语义逐字等价。
        var mergedSharePrev = allocationTaskShare.TryGetValue(mergedTask.FinalDraftId, out var mergedShareCur)
            ? mergedShareCur
            : null;
        var mergedShareNext = mergedSharePrev is null
            ? new List<(string, decimal)>(1)
            : new List<(string, decimal)>(mergedSharePrev);
        // ── 2026-11-07 纵深防御：**同一需求不得在同一目标上重复计份额** ──
        //   生产路径本来由 `requireIdentityPreserving = multiBatch` 挡住（多批需求的第二批
        //   会因「目标已归批」被拒）；但本函数自身**没有任何去重**，直接连调两次就会把
        //   同一 `DemandKey` 追加两条 ⇒ ∑Share 翻倍、数量闭合被破坏（已有单元反证）。
        //   ⇒ 这里补一道与生产守卫**同向**的防御：目标上已存在该需求的份额就拒绝本次合并
        //     （返回 null = 交回调用方走正常排程，不产出错误份额）。
        //   ⚠ 语义边界：拒绝的是「**重复**合并」，不是「不允许合并」—— 首次合并不受影响。
        if (mergedSharePrev is not null
            && mergedSharePrev.Any(x => x.DemandKey == demand.LogicalDemandKey))
        {
            return null;
        }

        // ── 0号位 v1.7（2026-11-19）：份额血缘只记**被并入需求的原始净量**（锚点需求保持隐式，见下）──
        //   为什么锚点不显式登记：份额表既有契约是「被并入成员 + 历史成员」，锚点需求由 `SourceDraftId`
        //   隐式承担剩余量；显式登记会让 `allocationTaskShare` 的既有语义与既有回归（C2-02 等 5 例）漂移。
        //   圆整增量的归属问题在 Phase5 一侧解决：锚点量取**本执行批原始净量**（不是 `Quantity` 相减）。
        mergedShareNext.Add((demand.LogicalDemandKey, rawIncoming));
        ShareSet(allocationTaskShare, mergedTask.FinalDraftId, mergedShareNext);

        // 第6轮Merge修复：更新资源占用，包含Setup时间
        if (resourceOccupancy.ContainsKey(targetResourceId))
        {
            // 移除旧的时间窗（item1 接线：按含 Setup 的占用起点匹配）
            var oldWindows = resourceOccupancy[targetResourceId]
                .Where(w => w.Start == targetOccStart && w.End == targetTask.PlannedEndTime)
                .ToList();

            foreach (var oldWindow in oldWindows)
            {
                // 2026-10-08 COW：Merge 会改写目标资源的占用表 ⇒ 先脱钩再改
                EnsureOwned(resourceOccupancy, occupancyPristine, targetResourceId);
                resourceOccupancy[targetResourceId].Remove(oldWindow);
            }

            // 添加新的时间窗：Setup时间也占用资源
            var setupDuration = TimeSpan.FromMinutes((double)mergedTask.SetupTime);
            var resourceStart = mergedTask.PlannedStartTime - setupDuration;
            AddOccupancyWindow(resourceOccupancy, occupancyPristine, targetResourceId,
                new TimeWindow(resourceStart, newEndTime));
        }

        // item1 接线（阶段二）：产品时间线同步——Merge 是同物料合并（v1.2 §六 同产品语义，Setup 继承不变），
        // 仅占用末端延长：移除旧末端、登记新末端。
        constraints.ProductTimeline.Remove(targetResourceId, targetTask.PlannedEndTime, targetTask.MaterialId);
        constraints.ProductTimeline.Place(targetResourceId, newEndTime, targetTask.MaterialId, TimelinePlaceSource.Phase2MergeDetach);

        return mergedTask; // 合并成功，返回合并后的Task
    }

    /// <summary>
    /// OWN-P0-02（0号位 2026-10-10《APS_V1_1_20261010.md》§三）：把本需求并入一个**已落定的完整 Stage 执行批**。
    ///
    /// 做法 = **移出目标批 → 以「锚点需求身份 + 两需求数量之和」重跑完整排程 → 成功即落定，失败即原样恢复**。
    /// 为什么不是「就地延长目标批各工序」：复审 §三 要求的顺序是「C桶先形成合法 Stage 合批/独立排程候选，
    ///   再**联合比较**完整 Routing Path、Resource、Calendar、Direction、Setup、需求交付，选中后形成统一
    ///   Stage 执行批与**完整 Operation Task 链**」——只有重跑完整排程才能让合批候选与独立候选在同一套
    ///   硬约束（DAG 依赖、日历窗、Setup 规则、方向）下被真实评价；逐工序延长无法处理上游延长挤压下游。
    ///
    /// 锚点侧保留的**全部身份**：批键（`ExecutionBatchDraftKey`）、`SourceDraftId`、真实 `RouteCode/PathId`、
    ///   `ContinuationKey`；被吸收需求的份额进入 `allocationTaskShare`（Phase5 `mergeLineage` 消费），
    ///   ⇒ 「同一 Stage 执行批承载 N 个 Operation Task，多个需求份额各自可追溯」。
    ///
    /// ⚠ 合批**不得**为省 Setup 延误更紧急一方（M-02）：落定前按**两需求各自有效交期**双重把关（P0-04 口径的多工序版）。
    /// </summary>
    /// <returns>合批后的代表 Task（完成时间最晚者，供候选比较取真实完成时间）；失败返回 null（已恢复目标批）。</returns>
    // 2026-11-07：`private` → `internal`，仅供 LPS.APS.Tests 直调（C2-04 三 Operation Stage 合批的数量闭合反证）
    internal FinalTaskDraft? TryMergeDemandIntoStageBatch(
        LogicalProductionDemand demand,
        List<OperationNode> operations,
        RoutingGraph routingGraph,
        string direction,
        List<FinalTaskDraft> targetBatch,
        ConstraintContext constraints,
        Dictionary<int, List<TimeWindow>> resourceOccupancy,
        List<FinalTaskDraft> scheduledTasks,
        Dictionary<string, List<(string DemandKey, decimal ShareQty)>> allocationTaskShare,
        Dictionary<string, LogicalProductionDemand> demandByKey,
        DateTime planningStart,
        DateTime planningEnd,
        DateTime dynamicMaterialFloor,
        StageOverlapParams stageOverlap,
        Dictionary<int, List<TimeWindow>>? occupancyPristine,
        out List<FinalTaskDraft> combinedTasks,   // OWN-P0-02：合批产出的**完整 Operation 链**（供候选比较取 Setup 总量）
        bool detachTaskList = true,   // 2026-10-19 性能：是否从 `scheduledTasks` **真摘除**（试排路径传 false，见摘除段注释）
        // ── 2026-10-20 十七刀：**擂台试排不留状态**（只在候选擂台用；真实落定路径传 false）──
        //   擂台每个锚点都完整跑一遍本方法，但**结果整份丢弃**（`:5509` 后胜者按 `bestMergeCombinedTasks` 重跑）。
        //   旧写法为此把占用表**逐资源深拷**（16k 实测 `DetachCopy` 6,362 ms = 12.9%，40k 50,650 ms = 12.5%），
        //   而拷贝只为「改完能丢」。现改为：**直接改真表**，跑完在这里用**现成的身份回滚**原样还原 ——
        //   与失败路径（`:7052`/`:7077`）走的是**同一套**函数，不是新写的回滚逻辑。
        bool discardAfterRun = false,
        // ── 0号位 v1.7（2026-11-19）两类小数：本需求**本批执行批键**（取原始净量用；null ⇒ 回落 demand.NetOutputQty）──
        string? incomingBatchKey = null)
    {
        combinedTasks = new List<FinalTaskDraft>();

        if (targetBatch.Count == 0) return null;
        var targetKey = targetBatch[0].ExecutionBatchDraftKey;
        if (targetKey is null) return null;   // 无批键 ⇒ 不构成执行批（FindMergeableStageBatches 已挡，防御）

        var anchorKey = targetBatch[0].SourceDraftId;
        if (!demandByKey.TryGetValue(anchorKey, out var anchorDemand)) return null;

        // 合批数量：锚点批**当前累计**数量（可能已含此前合批的份额）+ 本需求本批数量。
        //   0号位 v1.7（2026-11-19）：两类小数下必须回到**原始净量**求和后**一次 ceil**：
        //     · 锚点批原始量 = 本批 Q_raw（登记表）+ 已并入成员份额（血缘均为原始量）；
        //     · 本需求原始量 = 本批 Q_raw（登记表）或 demand.NetOutputQty（未圆整）；
        //     · A/B（续作）不套圆整 ⇒ 原值相加。
        //   否则 14.4(已圆整为15) + 14.4(已圆整为15) 会得 30，而正确结果是 ceil(28.8)=29。
        var rawIncomingQty = incomingBatchKey is not null
                             && constraints.RawBatchNetByExecutionBatchKey.TryGetValue(incomingBatchKey, out var rawInQty)
            ? rawInQty
            : demand.NetOutputQty;

        decimal combinedNet;
        var roundingEligibleForBatch = !demand.IsContinuation && targetBatch[0].ContinuationKey is null;
        if (roundingEligibleForBatch
            && constraints.RawBatchNetByExecutionBatchKey.TryGetValue(targetKey, out var rawAnchorQty))
        {
            var absorbedRaw = allocationTaskShare.TryGetValue(targetBatch[0].FinalDraftId, out var anchorShares)
                              && anchorShares.Count > 0
                ? anchorShares.Sum(s => s.ShareQty)
                : 0m;
            // 锚批自身的原始量在登记表里；血缘里是此前并入成员的原始量 ⇒ 合计即组原始净量。
            combinedNet = decimal.Ceiling(rawAnchorQty + absorbedRaw + rawIncomingQty);
        }
        else
        {
            combinedNet = targetBatch[0].Quantity + demand.NetOutputQty;
        }

        var combinedProc = targetBatch[0].PlannedProcessQty + demand.PlannedProcessQty;

        // 0号位 v1.7 N-11：投入侧按**实际执行量**同比例放大（与单工序 Merge 同一口径）。
        if (roundingEligibleForBatch
            && constraints.RawBatchNetByExecutionBatchKey.TryGetValue(targetKey, out var rawAnchorForProc))
        {
            var absorbedRawForProc = allocationTaskShare.TryGetValue(targetBatch[0].FinalDraftId, out var anchorSharesForProc)
                                     && anchorSharesForProc.Count > 0
                ? anchorSharesForProc.Sum(s => s.ShareQty)
                : 0m;
            var rawGroupForProc = rawAnchorForProc + absorbedRawForProc + rawIncomingQty;
            if (rawGroupForProc > 0m && combinedNet != rawGroupForProc)
            {
                combinedProc = combinedProc * combinedNet / rawGroupForProc;
            }
        }

        // 合并需求 = 锚点需求身份 + 两需求数量之和（其余字段逐字拷贝；`RequiredAvailableTime` 保留锚点值，
        //   非锚点一侧的交期保护由下方双重把关负责）。
        var combinedDemand = CloneDemandWithBatchQty(anchorDemand, combinedNet, combinedProc);

        // ── R06（0号位 2026-11-10《Batch_Code_Review_and_Action_Plan v1.0》§4-A3；2026-11-09 :418 点名本方法用锚批 AllocationSequence）──
        //   多工序 Stage 合批与单工序 `TryMergeDemandIntoTask`（`:10104`）同一条物料口径：
        //   合并保留锚批起点，若**被合并需求**（`demand` 自己的 AllocationSequence）物料要到更晚才可用，
        //   这次合批就把它提前消费了（锚批起点早于本条需求最早可用物料时刻 ⇒ 违反「缺料导致日期变晚」）⇒ 拒绝本次合批。
        //   ⚠ 回落到 `out _`：物料总量不足时 `GetMaterialEarliestTime` 返回 `isSufficient=false`、时点为各分段最晚值，
        //     同样会因「锚批起点早于该值时点」而拒绝，故无需单独判 `isSufficient`（与单工序同行一致）。
        var materialEarliest = GetMaterialEarliestTime(
            demand.AllocationSequence,   // 被合并需求自己的分配批，**不是**锚批
            demand.NetOutputQty,
            constraints,
            planningStart,
            dynamicMaterialFloor,
            out _);
        if (targetBatch[0].PlannedStartTime < materialEarliest)
        {
            return null;   // 锚批起点早于本条需求最早可用物料时刻 ⇒ 合并会把未到物料提前投入
        }

        // ── 快照（用于失败回滚；试排阶段作用于克隆表，落定阶段作用于真实表，两处语义一致）──
        long swDetach = SolverDiagnostics.HotspotStart();
        long swSeg1 = SolverDiagnostics.HotspotStart();   // 二次定位：摘除段第 1 块
        var removedTasks = new List<(int Index, FinalTaskDraft Task)>();
        var removedWindows = new List<(int ResourceId, TimeWindow Window)>();
        var removedTimeline = new List<(int ResourceId, DateTime End, int MaterialId)>();
        var removedShares = new List<(string FinalDraftId, List<(string DemandKey, decimal ShareQty)> Shares)>();

        // 1) Task（**单趟压缩**摘除，见 `RemoveTasksAtPositions`；`removedTasks` 按原索引升序登记，供回滚回插）
        // ── 2026-10-20 十三刀：**撤销**预建下标表，一律全表扫描定位 ──
        //   2026-10-19 那次整改把本段 15,437 ms 降下来，但分母是「84,110 次调用」——**含 97.3% 的试排**。
        //   试排路径随后已跳过列表摘除（`detachTaskList == false`，见下条），真正消费索引的只剩落定，
        //   实测仅 **3,080** 次；而索引每批都要建（**17,774** 次 × 22,296 条插入 ≈ 1.64 ms）。
        //   ⇒ 建 6 倍于用，且建表比扫描本身更贵 ⇒ 撤掉索引反而更快（回落 ≈ 3,080 × 0.45 ms ≈ 1.4 s）。
        //   本分支即 2026-10-19 之前的**原始路径**（逐条 `ids.Contains` 全表扫描），语义逐字未变。
        // ── 2026-10-19 性能：**试排路径跳过列表摘除**（`detachTaskList == false`）──
        //   试排调用（`TryMergeOrSchedule` 锚点循环内，`:4949`）传入的 `scheduledTasks` 是 `mrgTasks`
        //   —— 该处 `new List<>(scheduledTasks)` 新建的**丢弃副本**：`grep mrgTasks` 显示它只在建处
        //   （`:4946`）与传参处（`:4951`）出现，此后**从未被读**。整条试排链
        //   （`ScheduleDemandOperationsCore` → `ScheduleBackward`/`ScheduleForward` → 全部子方法）
        //   也**从不读任务列表**（实测本文件 `scheduledTasks` 在 `:1885` 与 `:4724` 之间零命中）。
        //   实测 63,854 次摘除里 **62,159 次（97.3%）来自试排** ⇒ 定位段（`DetachIndexBuild`
        //   约 3,3xx ms ≈ ΣPhase 的 7%）是**纯浪费**；去掉它**不改任何业务结果**（列表本来就被丢弃）。
        //   ⚠ 落定调用（真实 `scheduledTasks`，`:5278`）传默认 `true`，**照摘不误**，并保留原索引供失败回滚回插。
        //   ⚠ `removedTasks` **两种路径都必须登记全部目标 Task** —— 下方「摘占用窗 / 产品时间线 /
        //     份额」三段依赖它；试排路径索引填 `-1` 哨兵 ⇒ `RestoreStageBatchSnapshot` 跳过回插。
        var positions = new List<int>(targetBatch.Count);
        if (detachTaskList)
        {
            positions = ComputeDetachPositions(targetBatch, scheduledTasks);

            // 先按**原下标升序**登记要摘的 Task（此刻下标仍有效），供回滚按原索引回插。
            foreach (var p in positions)
            {
                removedTasks.Add((p, scheduledTasks[p]));
            }

            SolverDiagnostics.CountDetachShape(positions.Count, scheduledTasks.Count);
        }
        else
        {
            // 试排路径：列表是丢弃副本 ⇒ 不定位、不摘除；只登记 Task 对象供下方三段使用。
            foreach (var t in targetBatch)
            {
                removedTasks.Add((-1, t));
            }
        }

        SolverDiagnostics.HotspotEnd(swSeg1, SolverDiagnostics.Hotspot.DetachLocate);

        // 自高位起逐个摘除：每次 `RemoveAt` 只前移「该下标之后的尾巴」，k 个散点总搬移量最小。
        //   ⚠ **2026-10-19 实测否掉了「单趟压缩」替代方案**（曾改为逐元素前移 + `RemoveRange`）：
        //     实测形状 = **每次只摘 k=3 个**、列表 n≈8,673（`摘除段形状` 计数器，8k 档 63,854 次调用）。
        //     k 这么小时单趟压缩要搬 n 个元素、且逐元素写要走 GC 写屏障（约 7 ns/元素），
        //     而逐个 `RemoveAt` 走 `Array.Copy`（约 1.3 ns/引用）且只搬 k·n/2 ≈ 1.3 万个引用
        //     ⇒ 压缩版**理论更慢**，A/B 实测差异（−5%）落在机器噪声内、不可复现 ⇒ 撤回。
        long swSeg1b = SolverDiagnostics.HotspotStart();
        for (int k = positions.Count - 1; k >= 0; k--)
        {
            scheduledTasks.RemoveAt(positions[k]);
        }

        // 2026-10-20 二十九次定位：摘除落在真表还是试排副本（纯观测）。
        if (positions.Count > 0)
        {
            SolverDiagnostics.CountBatchGroupReconcileOutcome(
                ReferenceEquals(scheduledTasks, _batchGroupsSnapshotOwner) ? 4 : 5);
        }

        SolverDiagnostics.HotspotEnd(swSeg1b, SolverDiagnostics.Hotspot.DetachRemoveAt);

        // 2) 资源占用窗 / 3) 产品时间线登记 / 4) 份额血缘
        foreach (var (_, t) in removedTasks)
        {
            if (t.ResourceId is int rid)
            {
                var occStart = t.PlannedStartTime - TimeSpan.FromMinutes((double)t.SetupTime);
                var window = new TimeWindow(occStart, t.PlannedEndTime);

                // 2026-10-20 六次定位：按 task 计时会污染总量（已知），但这里只切三刀且每刀只包
                //   一次字典查找/二分，`HotspotEnd` 的开销（约 1.6M 次 × 约 100 ns ≈ 0.16 s）远小于
                //   待归因的 7.7 s，足够区分量级。纯观测。
                long swDetOcc = SolverDiagnostics.HotspotStart();

                // ⚠ 2026-10-19：此处**不放**逐 Task 的子埋点 —— 每 Task 一对 `HotspotStart/End`
                //   在 8k 档是 191,562 对，其自身开销会**污染** `MergeBatchDetach` 的总读数。
                //   该子段的一次性定位已完成（`DetachEnsureOwned` 1,063 ms / `DetachBookkeeping` 1,512 ms），
                //   结论：二者合计仅占 ΣPhase 约 2.8%，**不是**摘除段主体 ⇒ 不再保留逐 Task 埋点。
                // 2026-10-20 十次定位：把「拷」与「搬」分开量（12.49 µs/次 与常识差一个数量级）。
                long swDetCopy = SolverDiagnostics.HotspotStart();
                var occupancyCopied = EnsureOwnedCore(resourceOccupancy, occupancyPristine, rid);
                SolverDiagnostics.HotspotEnd(swDetCopy, SolverDiagnostics.Hotspot.DetachCopy);

                long swDetRem = SolverDiagnostics.HotspotStart();
                if (resourceOccupancy.TryGetValue(rid, out var windows))
                {
                    // 2026-10-20 六次定位：登记「是否真拷 + 该资源窗列表长度」⇒ 算拷贝份数与平均列表长。
                    SolverDiagnostics.CountDetachOccupancyShape(windows.Count, occupancyCopied);
                    // ── 2026-10-19 性能整改：占用窗列表**按 `(Start, End)` 升序**（不变式见
                    //   `AddOccupancyWindow` 二分插入 / `:2981` 明文注释），故用**同比较器二分**定位，
                    //   取代 O(每资源窗数) 的 `FindIndex`。
                    //   实测（2026-10-19 基准，resources=16 / FinalTask=11,124）：摘除段仍余 5,493 ms
                    //   全部来自这一行 —— 调用 84,110 次 × 约 3 个 Task × 每资源约 700 窗 ≈ **1.76 亿次比较**。
                    //   ⚠ 二分未命中 ⇒ **回落** `FindIndex`（原路径逐字保留）⇒ 结果不变，只影响快慢。
                    var idx = FindOccupancyWindowIndex(windows, window);
                    if (idx < 0)
                    {
                        SolverDiagnostics.CountDetachOccupancyBinaryMiss();
                        idx = windows.FindIndex(w => w.Start == window.Start && w.End == window.End);
                    }

                    if (idx >= 0)
                    {
                        removedWindows.Add((rid, windows[idx]));
                        windows.RemoveAt(idx);
                    }
                }
                SolverDiagnostics.HotspotEnd(swDetRem, SolverDiagnostics.Hotspot.DetachRemove);
                SolverDiagnostics.HotspotEnd(swDetOcc, SolverDiagnostics.Hotspot.DetachOccupancy);

                long swDetTl = SolverDiagnostics.HotspotStart();
                removedTimeline.Add((rid, t.PlannedEndTime, t.MaterialId));
                constraints.ProductTimeline.Remove(rid, t.PlannedEndTime, t.MaterialId);
                SolverDiagnostics.HotspotEnd(swDetTl, SolverDiagnostics.Hotspot.DetachTimeline);
            }

            long swDetSh = SolverDiagnostics.HotspotStart();
            if (allocationTaskShare.TryGetValue(t.FinalDraftId, out var shares))
            {
                removedShares.Add((t.FinalDraftId, shares));
                // 2026-10-20 十六刀：走日志版本 ⇒ 擂台上就地摘键、锚点结束由 `RollbackShareUndo` 精确还原。
                ShareRemove(allocationTaskShare, t.FinalDraftId);
            }
            SolverDiagnostics.HotspotEnd(swDetSh, SolverDiagnostics.Hotspot.DetachShare);
        }

        // ── V1_3 F-01（0号位 2026-10-10《APS_V1_3_20261010.md》§3，REWORK/BLOCKED）修复：**按插入身份回滚** ──
        //   上轮（AUD-1-003）已建「失败试排全状态回滚」，但**回滚方式本身是错的**（本轮 F-01）：
        //     旧实现记「每资源当前窗数」，失败时 `RemoveRange(count, Count-count)` **截尾**。
        //     而占用表是**有序插入**（`AddOccupancyWindow` 二分定位）—— 倒排 / 合批落定会把新窗插进
        //     列表**中间**；此时截尾删掉的是**列表尾部的旧合法窗**，试排新增的中间窗反而留下 ⇒
        //     既产生幽灵占用（INV-CAL-001 依旧未消），又**丢失既有合法占用**（新缺陷，后果更重）。
        //   修法 = **跟踪实际插入窗身份**（裁决 F-01 整改方向原话：「以快照精确还原或跟踪实际插入窗
        //     身份删除，禁止继续只按数量截尾；保持时间排序与 COW 语义。」）：
        //     · `occupancyInsertLog` 由 `AddOccupancyWindow` 逐次登记 `(资源, 窗)` **身份**；
        //     · 失败 / 违约时 `RollbackInsertedOccupancyWindows` **逆序按值身份**精确移除；
        //     · 资源键清理依据**试排前的键集**（`CaptureOccupancyResourceIds`），不再依赖窗数。
        //   ⚠ 不把「COW 通常隔离试排」当作允许真实落定失败时残留状态的理由：真实落定路径
        //     （`TryMergeDemandIntoStageBatch` 由 3611 行以**真实表**调用）非克隆，**必须**按身份回滚；
        //     试排克隆表上回滚是无害的（克隆随即丢弃），保持同一代码路径以便联验。
        long swSeg4 = SolverDiagnostics.HotspotStart();
        // 键集基线取入口拍的那一份（见 `_occupancyBaselineResourceIds`）；未走入口时回落现算。
        var occupancyBaselineResourceIds = _occupancyBaselineResourceIds ?? CaptureOccupancyResourceIds(resourceOccupancy);
        var occupancyInsertLog = new List<(int ResourceId, TimeWindow Window)>();
        var timelineBeforeRerun = constraints.ProductTimeline.Clone();
        SolverDiagnostics.HotspotEnd(swSeg4, SolverDiagnostics.Hotspot.DetachTail);
        SolverDiagnostics.HotspotEnd(swDetach, SolverDiagnostics.Hotspot.MergeBatchDetach);

        // ── 重跑完整排程：同一 Path、同一批键、完整 Operation 链 ──
        // 2026-11-16（FAMILY_CYL 整域归零真因）：合批重排的跨物料下界必须取
        //   `max(锚点下界, 被并入需求下界)`。旧实现只用被并入需求自己带进来的 floor，
        //   当锚点子件完工比被并入需求更晚时，重排会把锚点首道拉到锚点子件完工之前
        //   ⇒ Phase5 `下游.start < 上游.end + lag` 越序，整域归零。
        //   （锚点 = 本批最早落定的需求，其下界已在主循环写入 `constraints.DemandMaterialFloor`。）
        var mergedFloor = dynamicMaterialFloor;
        if (!string.IsNullOrEmpty(anchorKey)
            && constraints.DemandMaterialFloor.TryGetValue(anchorKey, out var anchorFloor)
            && anchorFloor > mergedFloor)
        {
            mergedFloor = anchorFloor;
        }

        combinedTasks = ScheduleDemandOperations(
            combinedDemand, operations, routingGraph, direction, constraints,
            resourceOccupancy, planningStart, planningEnd, mergedFloor, stageOverlap,
            targetKey, occupancyPristine, occupancyInsertLog);

        // 失败 ⇒ 原样恢复（不留下任何半成品状态），回落独立排程。
        if (combinedTasks.Count == 0)
        {
            // V1_3 F-01：按插入身份精确撤销试排写入（含**中间插入**），再恢复被移出的原批。
            SolverDiagnostics.CountOccupancyRollbackUnmatched(
                RollbackInsertedOccupancyWindows(
                    resourceOccupancy, occupancyBaselineResourceIds, occupancyInsertLog));
            constraints.ProductTimeline = timelineBeforeRerun;
            RestoreStageBatchSnapshot(
                scheduledTasks, removedTasks, removedWindows, removedTimeline, removedShares,
                resourceOccupancy, occupancyPristine, constraints, allocationTaskShare);
            return null;
        }

        // ── 交期保护（P0-04 的多工序版 / M-02）：合批不得把**任一**参与需求推过其有效交期 ──
        //   合并会延长批次占用 ⇒ 若把更紧急一方推违约，则合批方案**不可选**（不得为省 Setup 延误高优先需求）。
        var combinedEnd = DateTime.MinValue;
        foreach (var t in combinedTasks)
        {
            if (t.PlannedEndTime > combinedEnd) combinedEnd = t.PlannedEndTime;
        }

        // 判定期上界：客户 DATE ⇒ 交期日整天算按期（0号位 2026-10-31 v3.0:18）。见 `EffectiveDueJudgementBound`。
        var dueAnchor = constraints.EffectiveDueJudgementBound(anchorDemand);
        var dueCurrent = constraints.EffectiveDueJudgementBound(demand);
        var worsensAnchor = dueAnchor != DateTime.MaxValue && combinedEnd > dueAnchor;
        var worsensCurrent = dueCurrent != DateTime.MaxValue && combinedEnd > dueCurrent;

        // ── 2026-11-10 A4-3（0号位《Batch_Code_Review_and_Action_Plan v1.0》§4-A4）──
        //   上面两方只覆盖「锚批的**代表**源需求」与「本次需求」。锚批若此前已吸收过第三条需求
        //   （`allocationTaskShare[fid]` 里除代表源需求外的成员），**它的交期完全没被检查**
        //   ⇒ 合批可以把那个更早的历史成员推违约，而方案仍被判「合法」。
        //   单 Op 路径（`TryMergeDemandIntoTask` 的 `WidenDue`）已按份额全量校验，多 Op 必须同等。
        //   ⚠ 只做**收紧**：不改变 `worsensAnchor/worsensCurrent` 的既有判据，也不放宽任何门禁。
        //   ⚠ 读的是**摘除段**已经抓到的 `removedShares`，不是全局 `allocationTaskShare`：
//     前者就是「本锚批此刻真实承载的全部份额」（含此前并入的历史成员），且时序在重跑之前，
//     不受合批产生新 `FinalDraftId` 的影响。
        var worsensMember = false;
        if (!worsensAnchor && !worsensCurrent)
        {
            foreach (var (_, memberShares) in removedShares)
            {
                foreach (var (memberKey, _) in memberShares)
                {
                    // ── 2026-11-10 P0-R1（0号位《63c130e1 Batch Code Audit Guidance v1.0》§二）──
                    //   原来这里是 `continue` —— 份额成员在 `demandByKey` 里查不到，就**跳过它的交期检查**。
                    //   等价于「资料缺失 ⇒ 守卫放行」，是 Fail-Open：把没核过的成员当成合法。
                    //   ⚠ 与 A1（单 Op 侧）同向：单 Op 的 `ScanMergeCandidateRange` 遇到同类情形是**整条候选拒绝**，
                    //     多 Op 侧此前反而放行 —— 同一语义两套判据，正是 0号位 要求收口的地方。
                    //   ⇒ Fail Closed：查不到即视本锚批不可用，走下方统一回滚并 `return null`，
                    //     绝不因为缺资料而宣称物理可行。
                    if (!demandByKey.TryGetValue(memberKey, out var member))
                    {
                        SolverDiagnostics.CountMergeMemberKeyMissing();
                        worsensMember = true;
                        break;
                    }

                    var memberDue = constraints.EffectiveDueJudgementBound(member);
                    if (memberDue != DateTime.MaxValue && combinedEnd > memberDue)
                    {
                        worsensMember = true;
                        break;
                    }
                }
                if (worsensMember) break;
            }
        }

        if (worsensAnchor || worsensCurrent || worsensMember)
        {
            // V1_3 F-01：本路径试排**已成功**（`combinedTasks` 非空）⇒ 其占用/时间线写入必须按身份整体回滚。
            SolverDiagnostics.CountOccupancyRollbackUnmatched(
                RollbackInsertedOccupancyWindows(
                    resourceOccupancy, occupancyBaselineResourceIds, occupancyInsertLog));
            constraints.ProductTimeline = timelineBeforeRerun;
            RestoreStageBatchSnapshot(
                scheduledTasks, removedTasks, removedWindows, removedTimeline, removedShares,
                resourceOccupancy, occupancyPristine, constraints, allocationTaskShare);
            combinedTasks = new List<FinalTaskDraft>();   // 未落定 ⇒ 不得把产出当作合批结果外传
            return null;
        }

        // ── 2026-10-20 十七刀：擂台试排 ⇒ **跑完即整份还原**，只把产出链外传供候选比较 ──
        //   本段与失败路径（`:7052`/`:7077`）**调用同一套回滚函数**，顺序也一致
        //   （先按插入身份撤占用 → 还原时间线 → `RestoreStageBatchSnapshot` 补回被移出的窗/时间线/份额/Task）。
        //   ⚠ 调用方在 discard 模式下传 `occupancyPristine = null`（关掉写时复制）且 `detachTaskList = false`，
        //     所以此处「真表」上的改动恰好等于上面登记的那几条：
        //       · 摘除段登记的 `removedWindows` / `removedTimeline` / `removedShares`；
        //       · 重跑段经 `AddOccupancyWindow(..., occupancyInsertLog)` 登记的每一个插入窗。
        //     ⇒ 还原后占用表 / 时间线 / 份额表与进入本方法前**逐条相同**（不是近似、不是截尾）。
        if (discardAfterRun)
        {
            SolverDiagnostics.CountOccupancyRollbackUnmatched(
                RollbackInsertedOccupancyWindows(
                    resourceOccupancy, occupancyBaselineResourceIds, occupancyInsertLog));
            constraints.ProductTimeline = timelineBeforeRerun;
            RestoreStageBatchSnapshot(
                scheduledTasks, removedTasks, removedWindows, removedTimeline, removedShares,
                resourceOccupancy, occupancyPristine, constraints, allocationTaskShare);

            FinalTaskDraft discardedRepresentative = combinedTasks[0];
            foreach (var t in combinedTasks)
            {
                if (t.PlannedEndTime > discardedRepresentative.PlannedEndTime) discardedRepresentative = t;
            }

            // 不落定：`scheduledTasks.AddRange` 与份额登记都跳过（擂台不采纳任何状态）。
            return discardedRepresentative;
        }

        // ── 落定 ──
        scheduledTasks.AddRange(combinedTasks);

        // 份额账本：合批后**本批每条 Operation Task** 都承载同一份需求构成（含此前已并入的份额，不覆盖）。
        //   Phase5 `GetTaskDemandComposition` 据此展开 `mergeLineage`，锚点残余 = `Quantity - Σ已登记份额`。
        //   ⚠ 必须**逐 Task**登记，不能只登记末端 Task：Phase5 `ValidateHardResult` 的闭合校验是
        //     **逐 (需求 × 工序)** 的（`compositionByDemandOp`）—— 若上游 Task 无血缘，其构成会退化成
        //     「锚点需求 × 整批数量 50」，而该需求的声明量只有 30 ⇒ 误报「数量未闭合」。
        //     （实际落到 AllocationTaskShare 的仍只有**末端** Task —— `GenerateAllocationShares` 用
        //       `downstreamTasks` 过滤，与 `mergeLineage` 的登记范围无关。）
        // ── AUD-1-001（0号位 2026-10-10《APS_V1_2_20261010.md》§3，P0/CONFIRMED）修复 ──
        //   **按需求取「一份」规范构成，不得按 Operation 累加物理份额。**
        //
        //   缺陷：被移出批的 N 条 Operation Task **各自**登记同一份需求构成（这是 Phase5 逐 (需求 × 工序)
        //     闭合所必需的，见上方注释）；但旧写法把 `removedShares` **逐条** AddRange 进新批份额，
        //     同一份份额于是被算了 N 遍。静态反例（裁决 §3 原文场景）：
        //       A30+B20 先合成 50 件批（3 工序，每 Task 各持 [A30,B20]）⇒ 再合 C10 时
        //       removedShares = [(t1,[A30,B20]),(t2,[A30,B20]),(t3,[A30,B20])]
        //       ⇒ 旧写法得 B20×3 + C10 = 70，而新批 Task 数量只有 60
        //       ⇒ Phase5 `ValidateHardResult` 的逐 (需求×工序) 闭合校验必然失真/误报
        //         （B 份额膨胀、A 锚点份额被淹没）。
        //
        //   正解：按 `DemandKey` **去重**取一份规范构成（各 Operation 副本同值，首见即取 —— 同一份份额
        //     在同一执行批内**只可按需求真实归属计一次**，B-003 / INV-QTY-001 / INV-OUT-001），
        //     再映射到新批**每条** Task（保证 Phase5 逐工序闭合仍可展开）。
        var shareList = new List<(string DemandKey, decimal ShareQty)>();
        var seenShareDemandKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (_, shares) in removedShares)
        {
            foreach (var (demandKey, shareQty) in shares)
            {
                if (seenShareDemandKeys.Add(demandKey))
                {
                    shareList.Add((demandKey, shareQty));
                }
            }
        }

        // 本需求自身份额：同键不得重复累加（`FindMergeableStageBatches` 已保证目标批属**另一条需求**，
        //   此处仅为防御性合并 —— 真同键时按数量相加，绝不静默丢份额）。
        var currentShareIdx = shareList.FindIndex(
            s => string.Equals(s.DemandKey, demand.LogicalDemandKey, StringComparison.Ordinal));
        if (currentShareIdx >= 0)
        {
            shareList[currentShareIdx] =
                (demand.LogicalDemandKey, shareList[currentShareIdx].ShareQty + rawIncomingQty);
        }
        else
        {
            // 0号位 v1.7：份额记**原始净量**（第二类的执行量已圆整，不能写进需求份额）
            shareList.Add((demand.LogicalDemandKey, rawIncomingQty));
        }

        foreach (var combinedTask in combinedTasks)
        {
            ShareSet(allocationTaskShare, combinedTask.FinalDraftId,
                new List<(string DemandKey, decimal ShareQty)>(shareList));
        }

        // 候选比较用代表 Task = 完成最晚者（真实完成时间，取代「并入既有 Task 无完成时间」的占位）。
        FinalTaskDraft representative = combinedTasks[0];
        foreach (var t in combinedTasks)
        {
            if (t.PlannedEndTime > representative.PlannedEndTime) representative = t;
        }
        return representative;
    }

    /// <summary>
    /// OWN-P0-02：恢复 <see cref="TryMergeDemandIntoStageBatch"/> 移出的目标 Stage 执行批（失败回滚）。
    /// 恢复顺序与移除顺序相反：份额 → 产品时间线 → 资源占用窗 → Task（按原索引升序回插，位置与原状一致）。
    /// </summary>
    private static void RestoreStageBatchSnapshot(
        List<FinalTaskDraft> scheduledTasks,
        List<(int Index, FinalTaskDraft Task)> removedTasks,
        List<(int ResourceId, TimeWindow Window)> removedWindows,
        List<(int ResourceId, DateTime End, int MaterialId)> removedTimeline,
        List<(string FinalDraftId, List<(string DemandKey, decimal ShareQty)> Shares)> removedShares,
        Dictionary<int, List<TimeWindow>> resourceOccupancy,
        Dictionary<int, List<TimeWindow>>? occupancyPristine,
        ConstraintContext constraints,
        Dictionary<string, List<(string DemandKey, decimal ShareQty)>> allocationTaskShare)
    {
        foreach (var (finalDraftId, shares) in removedShares)
        {
            allocationTaskShare[finalDraftId] = shares;
        }

        foreach (var (resourceId, end, materialId) in removedTimeline)
        {
            constraints.ProductTimeline.Place(resourceId, end, materialId, TimelinePlaceSource.Phase2Rebuild);
        }

        foreach (var (resourceId, window) in removedWindows)
        {
            AddOccupancyWindow(resourceOccupancy, occupancyPristine, resourceId, window);
        }

        foreach (var (index, task) in removedTasks)
        {
            // 2026-10-19 性能：`index < 0` = **试排路径的哨兵**（该路径根本没从 `scheduledTasks` 摘除，
            //   见 `TryMergeDemandIntoStageBatch` 的「试排路径跳过列表摘除」注释）⇒ 无需回插。
            if (index < 0) continue;

            scheduledTasks.Insert(index < scheduledTasks.Count ? index : scheduledTasks.Count, task);
        }
    }

    /// <summary>
    /// 摘除段第 1 块 —— **定位** `targetBatch` 各 Task 在 `scheduledTasks` 中的下标（升序）。
    ///   实现 = **全表扫描**（只读）：自高位起收集后反转成升序；同一 id 出现多次时**全部**收集
    ///   （与 2026-10-19 之前的原始实现逐字一致）。
    ///   原为 <see cref="TryMergeDemandIntoStageBatch"/> 内联代码，2026-10-19 **原样抽出（零逻辑改动）**，
    ///   以便试排路径**整段跳过**（见该处「试排路径跳过列表摘除」注释）。
    ///   2026-10-20 十三刀：撤销 2026-10-19 的「预建下标表」快路径 —— 实测建表 **17,774** 次
    ///   而真正消费仅 **3,080** 次（`ComputeDetachPositions` 调用数），且建表比扫描本身更贵
    ///   ⇒ 快路径整段删除，只留原扫描路径（语义逐字未变）。
    /// </summary>
    private static List<int> ComputeDetachPositions(
        List<FinalTaskDraft> targetBatch,
        List<FinalTaskDraft> scheduledTasks)
    {
        SolverDiagnostics.CountDetachPosCall();   // 2026-10-20 十二次定位：纯观测（本方法调用次数）
        var positions = new List<int>(targetBatch.Count);
        if (targetBatch.Count == 0) return positions;

        // ── 2026-10-20 二十刀：**引用身份优先、id 兜底**（判定结果与「按 id 收集」逐字等价）──
        //   改前：对整个任务表（16k 档 22,296 条）逐条算 `FinalDraftId` 的字符串哈希 + `HashSet<string>` 查找。
        //   实测（20 次定位，同轮比值口径）：`DetachLocate` 占 ΣPhase **10.8%**，全表扫描 3,080 次
        //   ⇒ 单次约 0.9~1.8 ms，几乎全花在这 2.2 万次字符串哈希上。
        //   而命中只有 k≈3 条 ⇒ 先用 `ReferenceEquals` 对 k 个目标做指针比较：
        //     · 引用相等 ⇒ 必然 id 相等（同一对象）⇒ 直接命中，**不必**再比字符串；
        //     · 引用不等 ⇒ 回落原 `string.Equals(..., Ordinal)` —— 与 `StringComparer.Ordinal` 的
        //       `HashSet<string>` 判定**同值**（Ordinal 下「哈希相等 + 内容相等」⇔「内容相等」）⇒ 结果逐条相同。
        //   `targetDraftIds` 预先取一次，避免内层循环重复读属性。
        var targetDraftIds = new string[targetBatch.Count];
        for (int j = 0; j < targetBatch.Count; j++) targetDraftIds[j] = targetBatch[j].FinalDraftId;

        for (int i = scheduledTasks.Count - 1; i >= 0; i--)
        {
            var task = scheduledTasks[i];
            for (int j = 0; j < targetBatch.Count; j++)
            {
                if (ReferenceEquals(task, targetBatch[j])
                    || string.Equals(task.FinalDraftId, targetDraftIds[j], StringComparison.Ordinal))
                {
                    positions.Add(i);
                    break;
                }
            }
        }

        positions.Reverse();
        return positions;
    }

    /// <summary>
    /// V1_3 F-01：占用表**基线资源键集** —— 试排前记录已存在的资源键，供回滚判定「哪些键是试排新建的」。
    /// ⚠ 旧实现（按「每资源窗数」记水位、回滚时截尾）**已被 0号位 裁决判为缺陷（F-01）**：
    /// 有序插入会把新窗插到列表**中间**，按数量截尾会删掉**旧的合法窗**、留下**新窗幽灵**。
    /// 现改为**按插入身份**回滚（见 <see cref="RollbackInsertedOccupancyWindows"/>），本方法只负责键集。
    /// </summary>
    internal static HashSet<int> CaptureOccupancyResourceIds(
        Dictionary<int, List<TimeWindow>> occupancy)
    {
        var ids = new HashSet<int>();
        foreach (var resourceId in occupancy.Keys)
        {
            ids.Add(resourceId);
        }
        return ids;
    }

    /// <summary>
    /// V1_3 F-01：按**插入身份**精确回滚试排期间写入的占用窗。0号位 裁决 F-01 整改方向：
    /// 「以快照精确还原或**跟踪实际插入窗身份删除**，禁止继续只按数量截尾；保持时间排序与 COW 语义。」
    ///   · 逆序处理 <paramref name="insertLog"/>，每条按其 `(资源, 窗)` **值身份**在有序表中二分定位并移除；
    ///     <see cref="TimeWindow"/> 是值结构，且同一资源上的窗**互不重叠** ⇒ 值身份即唯一身份，移除无歧义。
    ///   · 逆序是必要的：同资源多次插入时后插的窗可能排在先插的窗之前，逆序保证每步都在「当前表」中命中。
    ///   · 条目找不到 ⇒ 说明该窗并非本次插入（不应发生）⇒ **不静默跳过**：计入返回值供调用方观测，
    ///     **绝不退化为「删别的窗来凑数」**。
    ///   · 收尾：资源键**不在** <paramref name="baselineResourceIds"/> 中且已清空 ⇒ 整键移除（回到「该资源无占用」初态）；
    ///     在基线中 ⇒ 保留空列表（调用方随后由 <see cref="RestoreStageBatchSnapshot"/> 把原批窗按原值加回）。
    ///     **扫描范围 = `insertLog` 的资源键**（2026-10-26 A-4 第二刀）：键集在
    ///     `InitializeResourceOccupancy` 之后恒定 ⇒ 能变空的键必在本次 `insertLog` 内，扫全键是白烧。
    /// 有序不变式：全程只做「有序表内定位 + 移除」，不破坏 `Start` 升序。
    /// </summary>
    /// <returns>**未命中**（日志中的窗在表中不存在）的条目数 —— 正常恒为 0；非 0 说明有代码绕过本日志写占用表。</returns>
    internal static int RollbackInsertedOccupancyWindows(
        Dictionary<int, List<TimeWindow>> occupancy,
        HashSet<int> baselineResourceIds,
        List<(int ResourceId, TimeWindow Window)> insertLog)
    {
        var unmatched = 0;
        var swRollback = SolverDiagnostics.HotspotStart();
        var maxWindowLen = 0;

        // ── 2026-10-26 A-4 第二刀（上）：小日志逐条身份删除；大日志**按资源聚合、一次压实** ──
        //   逐条写法 = `IndexOfWindow`（O(log W)）+ `RemoveAt`（**O(W) 整表搬移**）⇒ 一次试排插 k 条、
        //   表里 W 条，回滚就是 k 次整表搬移 = O(k·W)。PV190 单条需求卡 861 秒就压在这条二次项上。
        //   聚合写法 = 按资源把「待删值集合」建一次（O(k)），每条列表只做**一次**压实（O(W_r)）
        //   ⇒ O(k + Σ_r (W_r + k_r))：**搬移次数与 k 无关**。
        //   等价性（三条，逐条对得上才允许这么改）：
        //     ① 同资源内窗按 `(Start, End)` **值唯一**（`AddOccupancyWindow` 有序插入不变式 +
        //        该处与 `:2981` 的「窗互不重叠 ⇒ 值身份即唯一身份」注释）⇒ 「按值删」删的正是「逐条二分删」那批；
        //     ② 压实**保持剩余窗的相对次序** ⇒ 有序不变式仍然成立，读端二分前提不动；
        //     ③ `unmatched` 口径不变 = Σ(日志条数 − 表内实际命中数)；同值重复时逐条法第 2 次也会未命中
        //        ⇒ 与「按 min 计数」逐条相同。
        //   ⚠ **阈值必须同时看 k 和 W**（2026-10-26 自查纠正）：搬移量是 `k × W` 条窗，不是 k 条。
        //     整链重跑一次通常只插 3~15 个窗（k 小），但若被触及资源上已有**上万条窗**（W 大），
        //     逐条仍是 k 次整表搬移 ⇒ 只按「条数 > 32」判会让这刀在生产里**一次都不触发**。
        //     ⇒ 判据 = 条数多（>32）**或** 被触及资源的窗表长（≥128，顺带抽样前 4 条日志）任一成立即聚合。
        //   ⚠ 小 k + 小 W **仍走老路**：那条路径零分配，而回滚在生产里是百万次量级调用，
        //     不能每次都建字典 —— 这两条阈值是「分配成本 vs 搬移成本」的交叉点，不是业务参数。
        const int AggregateRollbackThreshold = 32;
        const int AggregateWindowProbe = 128;
        var useAggregate = insertLog.Count > AggregateRollbackThreshold;
        if (!useAggregate && insertLog.Count > 1)
        {
            var probeLimit = insertLog.Count < 4 ? insertLog.Count : 4;
            for (var i = 0; i < probeLimit; i++)
            {
                if (occupancy.TryGetValue(insertLog[i].ResourceId, out var probe)
                    && probe.Count >= AggregateWindowProbe)
                {
                    useAggregate = true;
                    break;
                }
            }
        }

        if (!useAggregate)
        {
            for (var i = insertLog.Count - 1; i >= 0; i--)
            {
                var (resourceId, window) = insertLog[i];
                if (!occupancy.TryGetValue(resourceId, out var windows))
                {
                    unmatched++;
                    continue;
                }

                if (windows.Count > maxWindowLen) maxWindowLen = windows.Count;

                var index = IndexOfWindow(windows, window);
                if (index < 0)
                {
                    unmatched++;
                    continue;
                }

                windows.RemoveAt(index);
            }
        }
        else
        {
            // ── 2026-10-26 A-4 第三刀：压实循环**不再逐窗查字典** ──
            //   上一版把「k 次二分 + k 次 RemoveAt」换成「一次压实」，但压实体对列表里
            //   **每一个窗**都做一次 `Dictionary<(long,long),int>.TryGetValue` ⇒ O(W) 次**元组哈希**。
            //   PV190 卡顿段实测（elapsed 426 s）：本方法 711,634 次、kMean=**4.3**、wMax=**2,341**，
            //   单次却要 **167 µs** —— 而同表同写法的 `DetachOccupancy`（二分定位 + 整表搬移，
            //   3,049,774 次）单次只要 **2.26 µs** ⇒ **搬移根本不是成本，O(W) 次哈希才是**（差 20 倍）。
            //   改法：列表按 `(Start,End)` 升序且值唯一 ⇒ 每个待删值**二分**定位拿下标（k_r 次二分，
            //   k_r ≤ kMean+ 余量），再对整表做**一次**前向压实，用排序后的下标数组 + 游标判定 ——
            //   全程整数比较、零哈希、零字典查找。
            //   等价性（三条，缺一条不成立）：
            //     ① 删掉的是同一批窗：二分用的是 `IndexOfWindow` 的同一下界（**严格 `<`**），
            //        命中的就是逐条法会删的那一条；
            //     ② 剩余窗相对次序不变 ⇒ 有序 + 互不重叠两条不变式照旧，读端二分前提不动；
            //     ③ `unmatched` 口径不变 = Σ(日志条数 − 表内实际命中数)；表内同值唯一 ⇒ 至多命中 1 条。
            var pending = new Dictionary<int, Dictionary<(long Start, long End), int>>();
            for (var i = 0; i < insertLog.Count; i++)
            {
                var (resourceId, window) = insertLog[i];
                if (!pending.TryGetValue(resourceId, out var perValue))
                {
                    perValue = new Dictionary<(long Start, long End), int>();
                    pending[resourceId] = perValue;
                }

                var key = (window.Start.Ticks, window.End.Ticks);
                perValue[key] = perValue.TryGetValue(key, out var seen) ? seen + 1 : 1;
            }

            // 待删下标暂存区：容量取日志条数（≥ 任一资源的去重值个数），一次分配、复用。
            var dropIndices = new int[insertLog.Count];

            foreach (var (resourceId, perValue) in pending)
            {
                if (!occupancy.TryGetValue(resourceId, out var windows))
                {
                    // 日志里有、表里连键都没有 ⇒ 逐条法会对每条都计一次未命中。
                    foreach (var pair in perValue)
                    {
                        unmatched += pair.Value;
                    }
                    continue;
                }

                if (windows.Count > maxWindowLen) maxWindowLen = windows.Count;

                var dropCount = 0;
                foreach (var pair in perValue)
                {
                    var index = IndexOfWindow(
                        windows,
                        new TimeWindow(new DateTime(pair.Key.Start), new DateTime(pair.Key.End)));
                    if (index >= 0) dropIndices[dropCount++] = index;

                    // 表内同值唯一 ⇒ 至多命中 1 条，其余日志条数即未命中（与逐条法逐值相同）。
                    unmatched += pair.Value - (index >= 0 ? 1 : 0);
                }

                if (dropCount == 0) continue;

                Array.Sort(dropIndices, 0, dropCount);

                var write = 0;
                var next = 0;
                for (var read = 0; read < windows.Count; read++)
                {
                    if (next < dropCount && dropIndices[next] == read)
                    {
                        next++;
                        continue;   // 丢弃这一条：写指针不前进 = 就地压实
                    }

                    windows[write++] = windows[read];
                }

                if (write < windows.Count)
                {
                    windows.RemoveRange(write, windows.Count - write);
                }
            }
        }

        // ── 2026-10-26 A-4 第二刀：清理段**不再扫全键** ──
        //   旧写法 `foreach (var resourceId in occupancy.Keys.ToList())` 每调用一次就分配并拷贝
        //   **全部资源键**（PV190 现场 21,865 个 ≈ 87 KB），而判定体**恒不成立**。
        //   2号位 2026-10-26 现场：托管栈 21 次采样中 **15 次（71%）** 落在本方法；单条需求可占 861 s。
        //   改为只扫「本次回滚涉及的资源键」：一个键能变空，只可能是本次 `insertLog` 里的窗被删掉
        //   ⇒ 候选集 ⊆ `insertLog` 的资源键，O(k)、零分配、结果逐位相同。
        //   键集恒定的四条码证（**缺一条本改法即不成立**，动这段前请先复核）：
        //     ① 键只在 `InitializeResourceOccupancy` 由 `request.Resources` 预建；
        //     ② `AddOccupancyWindow` 用 `occupancy[resourceId]` 取值（缺键直接抛）⇒ 产不出新键；
        //     ③ `EnsureOwnedCore` 的「新键」分支只 `return false`，不建键；
        //     ④ 基线在 `Schedule` 入口拍一次，两处整表采纳是同源克隆回填，键集不变。
        //   ⚠ 本段保留、不删除：一旦日后放开 ②（例如允许「采购占位」也入表），它仍是唯一的清理点。
        for (var i = insertLog.Count - 1; i >= 0; i--)
        {
            var rid = insertLog[i].ResourceId;
            if (baselineResourceIds.Contains(rid)) continue;
            if (!occupancy.TryGetValue(rid, out var windows) || windows.Count != 0) continue;
            occupancy.Remove(rid);
        }

        SolverDiagnostics.CountOccupancyRollbackShape(insertLog.Count, maxWindowLen);
        SolverDiagnostics.HotspotEnd(swRollback, SolverDiagnostics.Hotspot.OccupancyRollback);
        return unmatched;
    }

    /// <summary>
    /// 有序窗表中的**值身份**定位（`(Start, End)` 精确相等）；未命中返回 -1。二分，O(log W)。
    /// ⚠ 下界条件必须是**严格**字典序 `<`（`w &lt; window` 才右移）。
    ///   若写成 `&lt;=`（= 与 <see cref="AddOccupancyWindow"/> 的**插入**下界同形），遇到**相等**窗还会继续右移
    ///   ⇒ 正好**越过**目标 ⇒ 永远返回 -1 ⇒ 回滚全部「未命中」而**一条也不撤销**
    ///   （实测：V1_3 F-01 判别性单测 5 例中 4 例因此红，`unmatched == 日志条数`）。
    ///   插入端用 `&lt;=` 是对的（等值窗插在其后、保持稳定），**查找端必须用 `&lt;`** —— 两端条件形状相似但语义相反。
    /// </summary>
    private static int IndexOfWindow(List<TimeWindow> windows, TimeWindow window)
    {
        int lo = 0, hi = windows.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            var w = windows[mid];
            if (w.Start < window.Start || (w.Start == window.Start && w.End < window.End)) lo = mid + 1;
            else hi = mid;
        }
        return lo < windows.Count && windows[lo].Start == window.Start && windows[lo].End == window.End
            ? lo
            : -1;
    }

    /// <summary>
    /// P0-08：同 PI 连续份额先于自由份额的稳定排序。
    /// 仅在「同 PI 组内」把 IsContinuation=true 的 demand 移到 IsContinuation=false 之前；
    /// 跨 PI 的相对顺序按「该 PI 首次出现的位置」保持，不破坏跨物料父子拓扑序
    ///（同一 PI 的连续/自由份额属于同一物料、同一拓扑层）。
    /// 无 PI（ProductionInstructionNo 为空）的 demand 不参与分组，保持原序。
    /// </summary>
    private static List<LogicalProductionDemand> OrderContinuityFirst(List<LogicalProductionDemand> demands)
    {
        // 无连续份额时直接返回原列表，避免无意义的排序开销与顺序扰动。
        if (demands.Count == 0 || !demands.Any(d => d.IsContinuation))
        {
            return demands;
        }

        var firstIndexByPI = new Dictionary<string, int>();
        for (var i = 0; i < demands.Count; i++)
        {
            var pi = demands[i].ProductionInstructionNo;
            if (string.IsNullOrEmpty(pi)) continue; // 无 PI 不分组
            if (!firstIndexByPI.ContainsKey(pi))
            {
                firstIndexByPI[pi] = i;
            }
        }

        return demands
            .Select((d, i) => new
            {
                Demand = d,
                Index = i,
                // 有 PI：用该 PI 首次出现的位置作为组主键；无 PI：用自身下标，保持原序不合并。
                GroupRank = string.IsNullOrEmpty(d.ProductionInstructionNo) ? i : firstIndexByPI[d.ProductionInstructionNo!]
            })
            .OrderBy(x => x.GroupRank)
            .ThenBy(x => x.Demand.IsContinuation ? 0 : 1)
            .ThenBy(x => x.Index)
            .Select(x => x.Demand)
            .ToList();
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
}

/// <summary>
/// 初始排程结果（Phase 2 输出）
/// </summary>
internal class InitialScheduleResult
{
    public List<FinalTaskDraft> ScheduledTasks { get; set; } = new();
    public List<string> UnscheduledDemandKeys { get; set; } = new();

    /// <summary>
    /// **PI 累计账快照**（2026-12-09，0号位 v2.30 §G6）：P2 结束时
    /// <see cref="PiStageCommitLedger"/> 的真实累计量，键 = `PI|MaterialId|Stage`。
    /// <para>只供诊断检查点保全；**不参与任何求解判定**，为空即表示本 Run 没有 PI 批登记。
    /// 早期出口（全域成环）不填，保持空表 —— 不伪造。</para>
    /// </summary>
    public Dictionary<string, decimal> PiStageCommitted { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// **PI 累计账的逐需求归属**（2026-12-16，0号位 v1.9 §6.2 / H2）：
    /// `LogicalDemandKey → [(PI, MaterialId, Stage, Qty)]`，由 <see cref="PiStageCommitLedger.SnapshotByDemand"/> 产出。
    /// <para>用途：Phase5 局部撤销（缺料剔除 / 共享供给硬闸 / DEPORD 隔离）时，按**该需求自己那几笔**
    /// 精确扣回 <see cref="PiStageCommitted"/>，不动同 (PI×物料×Stage) 键上其它需求的量。</para>
    /// <para>⚠ 与聚合账同笔登记、同笔回滚 ⇒ 逐需求求和 == 聚合账。
    /// 早期出口不填（保持空表，不伪造）；未带需求身份的登记不在本表。</para>
    /// </summary>
    public Dictionary<string, List<(string Pi, int MaterialId, string Stage, decimal Qty)>> PiStageCommittedByDemand
    { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// 2026-11-26（0号位 v1.8 §2.1）：各需求**已合法落定的净产出总量**，
    /// 供 Phase4 父件重评复用同一数量门禁（否则 Phase4 会绕过 Phase2 的逐边需求量判据）。
    /// </summary>
    public Dictionary<string, decimal> DemandLandedNet { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// P0-04修复：Merge M:N 份额追溯（Demand → Task 的份额血缘），
    /// 由 Phase2 产出并传递给 Phase5，避免合并批次的份额血缘丢失。
    /// Key = 合并后 Task 的 FinalDraftId，Value = 该 Task 承载的各 Demand 份额。
    /// </summary>
    public Dictionary<string, List<(string DemandKey, decimal ShareQty)>> AllocationTaskShare { get; set; } = new();

    /// <summary>
    /// P0-02 整改（0号位 (7).md §五）：本 Run 中因 ⑧块 Batch Policy **无合法批方案**而 fail-closed 的需求
    /// （`Min/Max/AllowSplit` 冲突，如 `Qty=10/Min=6/Max=6`）。与 `UnscheduledDemandKeys` 同步登记，
    /// 单独成列以区别于其它 Unscheduled 原因，供诊断与出口使用。
    /// </summary>
    public List<string> BatchPolicyConflicts { get; set; } = new();

    /// <summary>
    /// P0-01 整改（0号位 2026-10-08《未命名的Markdown文件 (1)(1).md》§四）：
    /// 本 Run 中因 **C 桶缺有效 Batch Policy**（`BATCH_POLICY_MISSING`）而 fail-closed 的需求。
    /// 与 <see cref="BatchPolicyConflicts"/> 分列 —— 两者原因类别不同，出口 Reason 亦不同。
    /// </summary>
    public List<string> BatchPolicyMissingDemandKeys { get; set; } = new();

    /// <summary>
    /// **2026-12-02（0号位 v2.6 I-07）**：Phase2 逐需求结构化出口诊断（与
    /// <see cref="Phase2BlockedDetails"/> 同时产出、同键同域）。
    /// Phase5/Phase4 直接读字段判出口根因，不做文本解析。
    /// </summary>
    public Dictionary<string, Phase2BlockDiagnostic> Phase2BlockDiagnostics { get; set; }
        = new(StringComparer.Ordinal);

    /// <summary>
    /// **2026-11-27（0号位 类别整改函 §二·02）**：本 Run 中因 **PI 合法量事实未知**
    /// （有真实 PI，但 `PiStageQuantityBaselines` 缺 `(PI, MaterialId, StageCode)` ⇒ Stage 合法自由量不可证）
    /// 而 fail-closed 的 C 桶需求。
    ///
    /// 与 <see cref="BatchPolicyMissingDemandKeys"/> **分列**：0号位 逐字「真实 PI 身份/自由量未知**另归**；
    /// **不得按 policy null 判 MISSING**」。出口码仍是冻结值（不改 15 码），但本列用于**单独统计**，
    /// 禁止再把这些需求计入「Batch 策略缺配」的根因影响数。
    /// </summary>
    public List<string> BatchPolicyPiContractPendingDemandKeys { get; set; } = new();

    /// <summary>
    /// **2026-10-13 新增**（0号位《未命名的Markdown文件4.md》§3.3）：本 Run 中因 Batch Policy
    /// **状态不可获得**（`BATCH_POLICY_STATE_UNAVAILABLE` ⇒ 输入契约缺陷）而 fail-closed 的需求。
    ///
    /// 与前两列**分列**：本列是**输入契约缺陷**（载荷无状态位 ⇒ 无法证明「确无规则」），
    /// **不是**业务治理 Issue（`BatchPolicyConflicts`）、**也不是**可信的业务 `MISSING`（`BatchPolicyMissingDemandKeys`）。
    /// 0号位 逐字：「`UNKNOWN / NOT_DELIVERED / LOAD_ERROR`……按现有运行错误/输入契约缺陷处理，
    /// **不能直接当 MISSING**；**不得静默失去净需求**」⇒ 本条即「未排 ＋ 净需求保留追溯」的登记点。
    /// </summary>
    public List<string> BatchPolicyUnavailableDemandKeys { get; set; } = new();

    /// <summary>
    /// **需求键 → 硬失败原因**（`BATCH_POLICY_MISSING` / `BATCH_POLICY_CONFLICT`）。
    ///
    /// P0-02（0号位 2026-10-08 §五）：Solver 内部必须明确区分「**可修复未排**」与「**硬业务失败**」。
    ///   本表就是硬失败登记：Phase4 读到即**跳过普通 Local Repair**（禁止绕过 Min/Max 硬约束），
    ///   Phase5 读到即以本表值作为出口 `UnscheduledTaskResult.Reason`。
    /// </summary>
    public Dictionary<string, string> BatchPolicyHardFailures { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// 0号位 v1.7 Q4 / N-05（2026-11-19）：**已按 PI/Stage 合法量部分排产**的需求
    /// （键 = `LogicalDemandKey`，值 = 可读明细）。
    ///
    /// 语义：本需求**有 Task 落定**（执行量已被压到 `floor(合法上限)`），但**原需求净量更大**
    ///   ⇒ 差额是**正常业务未排**，不是技术 ERROR。Phase5 据此：
    ///     ① 出口 `UnscheduledTaskResult.Reason = PI_LEGAL_QTY_OVER_LIMIT`，
    ///        `UnscheduledQty = 声明量 − 已落定构成量`（原始净量口径，非执行量口径）；
    ///     ② 该需求键纳入「允许 Σ<Q」的校验集合（P0-04 第 8 项与三层 L1 对部分落定的合法例外）。
    /// ⚠ 与 `BatchPolicyHardFailures` **分列**：本列**不是**硬业务失败（Phase4 可继续按已登记批方案修复），
    ///   但修复时**不得**放大到原需求净量（`ExecutionBatchPlans` 里登记的是**截断后**的批数量）。
    /// </summary>
    public Dictionary<string, string> PiLegalQuantityCapped { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// 0号位 v1.7 Q4 / N-06（2026-11-19）：**合法上限为 0 ⇒ 整条未排**的需求
    /// （键 = `LogicalDemandKey`，值 = 可读明细）。
    ///
    /// 与 `PiLegalQuantityCapped` 分开：本列**不产任何 Task**（不得伪造虚拟 Task、不得超 PI 量），
    ///   Phase4 **禁止**拿原需求净量去「修复」（那会直接突破法定上限）⇒ 由
    ///   <see cref="IsPiLegalQuantityBlocked"/> 在局部修复入口挡掉；Phase5 出口同上记
    ///   `PI_LEGAL_QTY_OVER_LIMIT` + 全额未排。
    /// </summary>
    public Dictionary<string, string> PiLegalQuantityBlocked { get; set; } = new(StringComparer.Ordinal);

    /// <summary>本需求是否因「PI/Stage 合法上限 = 0」而整条未排（Phase4 入口据此跳过普通修复）。</summary>
    public bool IsPiLegalQuantityBlocked(string logicalDemandKey)
        => PiLegalQuantityBlocked.ContainsKey(logicalDemandKey);

    /// <summary>
    /// **未落定执行批身份**（P0-03，0号位 2026-10-08 §六 / §十一-2）。
    ///
    /// 语义：Phase2 逐批落定时，首个失败批**及其后所有未试批**在此登记
    ///   （已落定的前序批**不登记** ⇒ Phase4 不得重新展开它们）。
    /// Phase4 `ExpandRepairUnits` 只按本表展开修复单元 ⇒ 需求级成功条件从
    ///   「任意一批修出」收紧为「**所有未落定批全部修出**」（§十一-2）。
    /// </summary>
    public List<FailedExecutionBatch> FailedExecutionBatches { get; set; } = new();

    /// <summary>
    /// P0-03+P0-15修复：技术失败标记（Routing非法、数据结构错误等）
    /// </summary>
    public bool TechnicalFailure { get; set; } = false;
    public string? TechnicalFailureReason { get; set; }

    /// <summary>
    /// **2026-10-25 新增**（响应 2号位《单域可复现样本与自查方式》§7.1）：需求键 → Phase2 **自报的出口正文**。
    ///
    /// 【它解决什么】Phase2 里能让一条需求「0 Task 且槽位检索 0 次」的出口有十几条，**全都不留字**，
    ///   出口只能落到 Phase5 的泛化 `Phase 2 初始排程失败，Phase 4 修复未成功` ⇒
    ///   「0 次」到底是「物料不足」「无合格资源」「没有工序」还是「批未落定」**分不出来**，
    ///   而这几条指向完全相反的方向（采购 / 工艺主数据 / 产能日历 / 批策略）。
    ///
    /// 【使用边界】**只做 `SolveTraceNote.Message` 的人可读正文**。
    ///   不改 `UnscheduledTaskResult.Reason`、不改任何既有归属、不改 `Success`、不改任务集合。
    ///   同一需求多次尝试（Routing 候选 / 批方案候选 / 倒排转正排）时只保留**最后一次**。
    /// </summary>
    public Dictionary<string, string> Phase2BlockedDetails { get; set; } = new(StringComparer.Ordinal);

    /// <summary>某需求是否属**硬业务失败**（Batch Policy 缺失 / 冲突）—— Phase4 据此禁止普通修复。</summary>
    public bool IsBatchPolicyHardFailure(string logicalDemandKey)
        => BatchPolicyHardFailures.ContainsKey(logicalDemandKey);
}

/// <summary>
/// **未落定执行批**（P0-03，0号位 2026-10-08《未命名的Markdown文件 (1)(1).md》§六）。
///
/// 0号位 指定字段：`LogicalDemandKey` / `ExecutionBatchDraftKey` / `BatchQty` / `RouteCode` / `PathId`。
///   `RouteCode` / `PathId` 在「本批已选出路径但落定失败」时有值；「尚未被尝试的批」为 null
///   （Phase4 修复时按 `TryGetBatchRoutingGraph` 既有解析顺序取图，不在此处猜）。
/// Scheduling 内部类型，**非 1↔2 契约面**（不动 Core）。
/// </summary>
internal sealed record FailedExecutionBatch(
    string LogicalDemandKey,
    string ExecutionBatchDraftKey,
    int Ordinal,
    decimal BatchQty,
    decimal BatchPlannedProcessQty,
    string? RouteCode,
    long? PathId);
