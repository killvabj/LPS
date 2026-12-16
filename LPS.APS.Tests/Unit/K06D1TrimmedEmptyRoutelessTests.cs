using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;
using OperationResourceEligibility = LPS.APS.Core.Entities.APS.OperationResourceEligibility;
using RoutingOperation = LPS.APS.Core.Entities.APS.RoutingOperation;
using RoutingDependency = LPS.APS.Core.Entities.APS.RoutingDependency;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **2026-12-16 D1 剩余项：251 条「裁空」（P2_NO_OPERATIONS）固定反例（1号位 自建，不改他人测试）。**
///
/// <para>v1.9 §1 D1 明写「1127 链/Dept/OP 相关真 U、**251 裁空**、16201 未证终态…
/// **合法无 OP 按 Stage WORK LT，含混合链**」。本类专攻 251 裁空。</para>
///
/// <para>**实测分类**（`13_D1_裁空251逐条分类.tsv`，按真实绑定链 ＋ 工序行 Stage 逐条判）：
/// **A1 混合链 21 条**（起点无 OP 但**链序在后**有 OP：BJ_MACH 13 / BJ_EXTRU 8）；
/// **A2 剩余只余 LT 114 条**（起点之后全链无 OP：CN_SURF 112 / BJ_SURF 2）；
/// **B 链与工艺不一致 116 条**（工序行 Stage 全不在链内：CN6_MACH 90 / TJ_OUTS 18 / SH_MACH 8）。</para>
///
/// <para>**根因**：`GetOperationsFromStage:3669-3678` 起点 Stage 在图里无工序即返回空；
/// 调用方 `:1594` 全候选空 ⇒ 直接 `P2_NO_OPERATIONS` 未排，**该分支没有 routeless 检查**。
/// 而 `IsRoutelessTimingOnly:417` 的条件③「物料含工序行即 return false」只适用于**完全无图**分支
/// （防 BuildRoutingGraphs 缺陷被掩盖），**不适用于「图建好了、起点阶段合法无 OP」**。
/// ⇒ A1/A2 共 135 条被误判未排。</para>
///
/// <para>⚠ 只调公开入口 `FiniteCapacitySolver.SolveAsync`，纯内存、不触库、不读写文件。
/// 既有 `PhaseTwoRoutelessTimingOnlyTests`（无图分支 6 例）**不改**，本类另建并加回归保护。</para>
/// </summary>
public sealed class K06D1TrimmedEmptyRoutelessTests
{
    private static readonly DateTime Day = new(2027, 1, 11, 0, 0, 0);
    private const int M = 1;
    private const int Dept = 100;

    private readonly FiniteCapacitySolver _solver = new();

    private static RoutingOperation Op(string stage, string op, string mode = "UNCONSTRAINED")
        => new()
        {
            MaterialId = M, ProductionDepartmentId = Dept, RouteCode = "RT", PathId = 1,
            StageCode = stage, OperationCode = op, OperationName = op,
            OperationPlanningMode = mode, StandardDuration = 60m
        };

    /// <summary>
    /// 夹具：链两段 STAGE1(10)/STAGE2(20)；工序行只放在 <paramref name="opStages"/> 指定的 Stage。
    /// 工序用 UNCONSTRAINED（合法非资源模式）⇒ 不需资源/日历即可落 Task，隔离掉找槽干扰。
    /// </summary>
    private static DomainSolveRequest Build(
        string[] opStages,
        string startStage,
        (string Stage, int Seq)[]? chain = null,
        (string Stage, decimal Hours)[]? leadTimes = null,
        bool withWorkWindow = true,
        bool withDeptContext = true,
        string direction = "FORWARD",
        bool isContinuation = false,
        string? productionInstructionNo = null,
        decimal dueDayOffset = 20m,
        bool withResource = false,
        bool withEarlierSibling = false)
    {
        chain ??= new[] { ("STAGE1", 10), ("STAGE2", 20) };
        leadTimes ??= new[] { ("STAGE1", 7m), ("STAGE2", 3m) };
        var ops = opStages.Select((s, i) => Op(s, "OP" + i,
            withResource ? "FINITE_RESOURCE" : "UNCONSTRAINED")).ToList();

        var demands = new List<LogicalProductionDemand>
        {
            new()
            {
                LogicalDemandKey = "D1", PlanVersionId = 1, DomainKey = "D",
                AllocationSequence = 1, DemandKey = "D1",
                MaterialId = M, FactoryId = 1,
                StartStageCode = startStage, StartOperationCode = null,
                NetOutputQty = 10m, PlannedProcessQty = 10m,
                RequiredAvailableTime = Day.AddDays((double)dueDayOffset),
                RouteCode = null, PathId = null,
                IsContinuation = isContinuation,
                ProductionInstructionNo = productionInstructionNo
            }
        };
        // 合批反例用：邻需求 D2 **直接从 STAGE2 起排**（无链首段），AllocationSequence=0 ⇒ 先排，
        //   其 Task 落在 PlanningStart；D1（链首 STAGE1→STAGE2）随后可能并入这条更早的 Task。
        if (withEarlierSibling)
        {
            demands.Add(new LogicalProductionDemand
            {
                LogicalDemandKey = "D2", PlanVersionId = 1, DomainKey = "D",
                AllocationSequence = 0, DemandKey = "D2",
                MaterialId = M, FactoryId = 1,
                StartStageCode = "STAGE2", StartOperationCode = null,
                NetOutputQty = 10m, PlannedProcessQty = 10m,
                RequiredAvailableTime = Day.AddDays(20),
                RouteCode = null, PathId = null
            });
        }

        return new DomainSolveRequest
        {
            PlanVersionId = 1,
            DomainKey = "D",
            PlanningStart = Day,
            PlanningEnd = Day.AddDays(90),
            LogicalProductionDemands = demands,
            RoutingOperations = ops,
            RoutingDependencies = new List<RoutingDependency>(),
            OperationResourceEligibility = withResource
                ? ops.Select(o => new OperationResourceEligibility
                {
                    MaterialId = M, ProductionDepartmentId = Dept, RouteCode = "RT", PathId = 1,
                    OperationCode = o.OperationCode, ResourceId = 1, Priority = 1, CapacityFactor = 1m
                }).ToList()
                : new List<OperationResourceEligibility>(),
            MaterialStageDepartmentContexts = withDeptContext
                ? chain.Select(s => new MaterialStageDepartmentContextDto
                {
                    MaterialId = M, StageCode = s.Stage, ProductionDepartmentId = Dept
                }).ToList()
                : new List<MaterialStageDepartmentContextDto>(),
            DepartmentWorkWindows = withWorkWindow
                ? new[]
                {
                    new DepartmentWorkWindow
                    {
                        FactoryId = 1, DepartmentId = Dept, Start = Day, End = Day.AddYears(100)
                    }
                }
                : Array.Empty<DepartmentWorkWindow>(),
            StageLeadTimes = leadTimes.Select(l => new StageLeadTimeFact
            {
                MaterialId = M, StageCode = l.Stage, LeadTimeHours = l.Hours, MatchLevel = "DEPT_EXACT"
            }).ToList(),
            StageSequenceChains = new List<StageSequenceChain>
            {
                new()
                {
                    MaterialId = M,
                    Stages = chain.Select(s => new StageSequenceStep
                    {
                        StageCode = s.Stage, StageSeq = s.Seq,
                        StageFactoryCode = "F1", StageFactoryId = 1
                    }).ToList()
                }
            },
            ExecutionConstraints = Array.Empty<ExecutionConstraint>(),
            Resources = withResource
                ? new List<ResourceDefinition>
                {
                    new() { ResourceId = 1, ResourceCode = "R1", FactoryCode = "F1", Capacity = 1m }
                }
                : new List<ResourceDefinition>(),
            CalendarSlots = withResource
                ? new List<ResourceCalendarSlot>
                {
                    new() { ResourceId = 1, Start = Day, End = Day.AddYears(100), IsAvailable = true }
                }
                : new List<ResourceCalendarSlot>(),
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters
                {
                    SchedulingDirection = direction, AllowMerge = true, AllowSplit = false
                },
                BatchPolicies = new[]
                {
                    new BatchPolicyRuleSnapshot
                    {
                        MaterialId = M, ProductionDepartmentId = Dept,
                        MinExecutionBatchQty = null, MaxExecutionBatchQty = null,
                        AllowSplit = false, AllowMerge = true
                    }
                },
                SetupTransitionRules = Array.Empty<SetupTransitionRuleSnapshot>()
            }
        };
    }

    // ══════════════════════════════════════════════════════════
    // A2：起点之后全链无 OP（实测 114 条）—— 剩余只余 LT，应只计时
    // ══════════════════════════════════════════════════════════

    /// <summary>
    /// **A2 核心**：工序只在 STAGE1（起点之前，已完成），起点 STAGE2 合法无 OP 且有 LT 有 WORK 窗
    /// ⇒ 按冻结「无 Routing Stage 只形成 StageTimingNode」，**不得计未排**。
    /// 现状：`P2_NO_OPERATIONS` 误判未排（实测 CN_SURF 112 条 / BJ_SURF 2 条即此形状）。
    /// </summary>
    [Fact]
    public async Task A2_起点之后全链无OP_有LT有窗_应只计时不计未排()
    {
        var result = await _solver.SolveAsync(Build(
            opStages: new[] { "STAGE1" }, startStage: "STAGE2"));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.DoesNotContain(result.UnscheduledTasks, u => u.DraftId == "D1");
    }

    /// <summary>A2 但**缺该段 LT** ⇒ 仍应未排（不得局部编时间）。</summary>
    [Fact]
    public async Task A2_缺起点段LT_仍应未排()
    {
        var result = await _solver.SolveAsync(Build(
            opStages: new[] { "STAGE1" }, startStage: "STAGE2",
            leadTimes: new[] { ("STAGE1", 7m) }));   // STAGE2 缺 LT

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Contains(result.UnscheduledTasks, u => u.DraftId == "D1");
    }

    /// <summary>A2 但**无 WORK 窗** ⇒ 仍应未排（不得假造时间、不得补 8h/7×24）。</summary>
    [Fact]
    public async Task A2_无WORK窗_仍应未排()
    {
        var result = await _solver.SolveAsync(Build(
            opStages: new[] { "STAGE1" }, startStage: "STAGE2", withWorkWindow: false));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Contains(result.UnscheduledTasks, u => u.DraftId == "D1");
    }

    /// <summary>A2 但**缺部门上下文** ⇒ 仍应未排（不猜部门）。</summary>
    [Fact]
    public async Task A2_缺部门上下文_仍应未排()
    {
        var result = await _solver.SolveAsync(Build(
            opStages: new[] { "STAGE1" }, startStage: "STAGE2", withDeptContext: false));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Contains(result.UnscheduledTasks, u => u.DraftId == "D1");
    }

    // ══════════════════════════════════════════════════════════
    // A1：混合链（实测 21 条）—— 起点无 OP，链序在后有 OP
    // ══════════════════════════════════════════════════════════

    /// <summary>
    /// **A1 核心**：工序只在 STAGE2（链序在起点之后），起点 STAGE1 合法无 OP 且有 LT
    /// ⇒ 应**从首个有 OP 的阶段起排**，起点段按 Stage WORK LT 前置，**不得整条未排**。
    /// 现状：`P2_NO_OPERATIONS`（实测 BJ_MACH 13 条 / BJ_EXTRU 8 条即此形状）。
    /// </summary>
    [Fact]
    public async Task A1_混合链_起点无OP后续有OP_应起排不得整条未排()
    {
        var result = await _solver.SolveAsync(Build(
            opStages: new[] { "STAGE2" }, startStage: "STAGE1"));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.DoesNotContain(result.UnscheduledTasks, u => u.DraftId == "D1");
        var task = Assert.Single(result.FinalTasks.Where(t => t.StageCode == "STAGE2"));
        // 前置无 OP 段 STAGE1 的 7h LT 必须已计入（不得跳过前置时间凭空起排）
        Assert.True(task.PlannedStartTime >= Day.AddHours(7),
            $"起点段 7h LT 未前置：实际开工 {task.PlannedStartTime:O}");
    }

    /// <summary>
    /// **修复后期望（原「现状钉住」例，2026-12-16 第二步落地时按约定转红并改期望）。**
    /// <para>改前本例钉的是缺陷现状：A1 形状被判 `P2_NO_OPERATIONS` 整条未排、`FinalTasks` 为空。
    /// 第二步落地后它**如期转红**（这正是它存在的目的：防止修复悄悄改变行为而无人察觉），
    /// 现按 v1.9 §6 第 84 行「支持 LT→OP」改为**修复后期望**。</para>
    /// <para>⚠ 与上方 A1 核心例的分工：那条验「排上了且开工 ≥ 7h」；本条**额外**验
    /// **不得在起点 STAGE1 造 Task**（该段合法无工序，只应形成 StageTimingNode），
    /// 且**不得整条消失**（U-003：既不在未排、也没有 Task ＝ 静默丢失）。</para>
    /// </summary>
    [Fact]
    public async Task A1修复后_起点段不得造Task_需求不得静默消失()
    {
        var result = await _solver.SolveAsync(Build(
            opStages: new[] { "STAGE2" }, startStage: "STAGE1"));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.DoesNotContain(result.UnscheduledTasks, u => u.DraftId == "D1");
        Assert.NotEmpty(result.FinalTasks);                                    // 不得静默丢失
        Assert.DoesNotContain(result.FinalTasks, t => t.StageCode == "STAGE1"); // 无 OP 段不造 Task
        Assert.All(result.FinalTasks, t => Assert.Equal("STAGE2", t.StageCode));
    }

    /// <summary>A1 但起点段**缺 LT** ⇒ 仍应未排（不得跳过前置时间凭空起排）。</summary>
    [Fact]
    public async Task A1_起点段缺LT_仍应未排()
    {
        var result = await _solver.SolveAsync(Build(
            opStages: new[] { "STAGE2" }, startStage: "STAGE1",
            leadTimes: new[] { ("STAGE2", 3m) }));   // STAGE1 缺 LT

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Contains(result.UnscheduledTasks, u => u.DraftId == "D1");
    }

    // ══════════════════════════════════════════════════════════
    // B / C：真数据不一致 —— 必须仍应未排（防本次修复放宽过头）
    // ══════════════════════════════════════════════════════════

    /// <summary>
    /// **不得借链外 Stage 的工序起排**：工序行只在链外 OTHER ⇒ 在范围链（STAGE1/STAGE2）内无 OP，
    /// 按冻结走 **Stage WORK LT 只计时**，**不得**拿 OTHER 的工序冒充本链的制造 Task。
    /// <para>⚠ 本例钉的是「不借链外工序」这条不变量。实测 B 类 116 条的真实形状
    /// （图存在却裁空）与本最小夹具不同，其归因另见 `13_D1_裁空251逐条分类.tsv`，本例不宣称覆盖那 116 条。</para>
    /// </summary>
    [Fact]
    public async Task 不借链外工序_在范围链无OP时只计时不产Task()
    {
        var result = await _solver.SolveAsync(Build(
            opStages: new[] { "OTHER" }, startStage: "STAGE1"));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Empty(result.FinalTasks);                                       // 不得借 OTHER 的工序产 Task
        Assert.DoesNotContain(result.FinalTasks, t => t.StageCode == "OTHER");
    }

    /// <summary>**C**：起点 Stage **不在链内** ⇒ 仍应未排（不得静默丢失，与既有反例5 同口径）。</summary>
    [Fact]
    public async Task C_起点不在链内_仍应未排()
    {
        var result = await _solver.SolveAsync(Build(
            opStages: new[] { "STAGE1" }, startStage: "NOT_IN_CHAIN"));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Contains(result.UnscheduledTasks, u => u.DraftId == "D1");
    }

    /// <summary>
    /// **回归保护**：起点 Stage **本身有工序行**时，行为必须逐字不变（正常起排）。
    /// 防本次修复把正常路径也改道。
    /// </summary>
    [Fact]
    public async Task 回归_起点Stage有工序行_正常起排不受影响()
    {
        var result = await _solver.SolveAsync(Build(
            opStages: new[] { "STAGE1", "STAGE2" }, startStage: "STAGE1"));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.DoesNotContain(result.UnscheduledTasks, u => u.DraftId == "D1");
        Assert.Contains(result.FinalTasks, t => t.StageCode == "STAGE1");
    }

    // ══════════════════════════════════════════════════════════
    // A1 第一步（r15096）：链首无 OP 段的提前期**登记**
    //   v1.9 执行函 §6 第 84 行明文「支持 LT→OP、OP→LT→OP、末LT」。
    //   本组只验「事实已登记」，**不验起排**——起排是第二步，尚未落。
    // ══════════════════════════════════════════════════════════

    /// <summary>
    /// **链首段现已登记**：起点 STAGE1 无 OP、链序在后 STAGE2 有 OP
    /// ⇒ `RoutelessLeadStepsByDemand` 必须出现一条 **`FromStageCode=空` / `ToStageCode=STAGE2`**
    /// 的段，legs 逐段带真实 LT。旧实现整段不登记 ⇒ 链首 LT 不可能成为硬下界。
    /// </summary>
    [Fact]
    public void A1第一步_链首无OP段_已登记From为空To为首个有OP阶段()
    {
        var req = Build(opStages: new[] { "STAGE2" }, startStage: "STAGE1");
        var ctx = new PhaseOneConstraintBuilder().BuildConstraints(req);

        Assert.True(ctx.RoutelessLeadStepsByDemand.TryGetValue("D1", out var steps),
            "链首段未登记 ⇒ 链首 LT 仍不可能成为硬下界");
        var head = Assert.Single(steps!.Where(s => s.FromStageCode.Length == 0));
        Assert.Equal("STAGE2", head.ToStageCode);
        var leg = Assert.Single(head.Legs);
        Assert.Equal("STAGE1", leg.StageCode);
        Assert.Equal(7m, leg.Hours);
        Assert.True(leg.LeadTimeResolved);
    }

    /// <summary>链首段**缺 LT** ⇒ 仍登记但 `LeadTimeResolved=false`，**不臆造 0 或 72h**。</summary>
    [Fact]
    public void A1第一步_链首段缺LT_登记但标未解析不臆造()
    {
        var req = Build(opStages: new[] { "STAGE2" }, startStage: "STAGE1",
            leadTimes: new[] { ("STAGE2", 3m) });   // STAGE1 缺 LT
        var ctx = new PhaseOneConstraintBuilder().BuildConstraints(req);

        Assert.True(ctx.RoutelessLeadStepsByDemand.TryGetValue("D1", out var steps));
        var head = Assert.Single(steps!.Where(s => s.FromStageCode.Length == 0));
        var leg = Assert.Single(head.Legs);
        Assert.False(leg.LeadTimeResolved);
    }

    /// <summary>
    /// **回归**：新登记**不得**被既有消费方命中 —— `RoutelessLeadTimePolicy.FindLegs`
    /// 要求 from/to 精确匹配**且均非空**，故链首段（From 空）与链尾段（To 空）都不参与既有硬约束。
    /// 本例用「起点本身有 OP」的正常需求验证：既有中间段口径逐字不变。
    /// </summary>
    [Fact]
    public void A1第一步回归_起点有OP时不产生链首段()
    {
        var req = Build(opStages: new[] { "STAGE1", "STAGE2" }, startStage: "STAGE1");
        var ctx = new PhaseOneConstraintBuilder().BuildConstraints(req);

        if (ctx.RoutelessLeadStepsByDemand.TryGetValue("D1", out var steps))
        {
            Assert.DoesNotContain(steps!, s => s.FromStageCode.Length == 0);
        }
    }

    /// <summary>
    /// **回归保护**：既有「完全无图 ＋ 输入含工序行」反例口径不受影响 ——
    /// 无图且物料含工序行 ⇒ 仍应未排（不得被本次修复放行）。
    /// </summary>
    [Fact]
    public async Task 回归_无图但输入含工序行_仍应未排()
    {
        // 工序行存在但缺部门上下文 ⇒ Phase1 剔光 ⇒ 无图；物料仍属"含工序行"
        var req = Build(opStages: new[] { "STAGE1" }, startStage: "STAGE1", withDeptContext: false);
        var result = await _solver.SolveAsync(req);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Contains(result.UnscheduledTasks, u => u.DraftId == "D1");
    }

    // ══════════════════════════════════════════════════════════
    // A1 第二步：消费链首段 —— 推进起点 ＋ 链首 LT 作**硬下界**
    //   权威：v1.9 执行函 §6 第 84 行「支持 **LT→OP**、OP→LT→OP、末LT」。
    //   ⚠ 本组每条都**同时**验「排上了」与「时间没被跳过」——
    //     只验「不在未排里」会被**静默丢弃**骗过（违反 U-003）。
    // ══════════════════════════════════════════════════════════

    /// <summary>
    /// **倒排也必须服从链首 LT**：倒排锚是交期，天然可能把首工序拉到 `PlanningStart` 之前。
    /// 硬下界若只加在正排，倒排就会**跳过前置工艺时间**（比未排更坏）。
    /// </summary>
    [Fact]
    public async Task A1第二步_倒排_链首LT仍为硬下界不得早于前置完成()
    {
        var result = await _solver.SolveAsync(Build(
            opStages: new[] { "STAGE2" }, startStage: "STAGE1", direction: "BACKWARD"));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.DoesNotContain(result.UnscheduledTasks, u => u.DraftId == "D1");
        var task = Assert.Single(result.FinalTasks.Where(t => t.StageCode == "STAGE2"));
        Assert.True(task.PlannedStartTime >= Day.AddHours(7),
            $"倒排跳过了链首 7h 前置：实际开工 {task.PlannedStartTime:O}");
    }

    /// <summary>
    /// **MIXED（先倒排、失败转正排）同样服从**：两条子路径共用同一硬下界收口，
    /// 不得只在其中一条生效。
    /// </summary>
    [Fact]
    public async Task A1第二步_MIXED_链首LT仍为硬下界()
    {
        var result = await _solver.SolveAsync(Build(
            opStages: new[] { "STAGE2" }, startStage: "STAGE1", direction: "MIXED"));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.DoesNotContain(result.UnscheduledTasks, u => u.DraftId == "D1");
        var task = Assert.Single(result.FinalTasks.Where(t => t.StageCode == "STAGE2"));
        Assert.True(task.PlannedStartTime >= Day.AddHours(7),
            $"MIXED 跳过了链首 7h 前置：实际开工 {task.PlannedStartTime:O}");
    }

    /// <summary>
    /// **链首 LT = 0 是合法命中值**：时间确定、不需要 WORK 窗，
    /// ⇒ 应正常起排，且开工不早于计划期起点（**不得**因「LT=0」被当作缺 LT 而误判未排）。
    /// </summary>
    [Fact]
    public async Task A1第二步_链首LT为0_合法起排不得误判缺LT()
    {
        var result = await _solver.SolveAsync(Build(
            opStages: new[] { "STAGE2" }, startStage: "STAGE1",
            leadTimes: new[] { ("STAGE1", 0m), ("STAGE2", 3m) }));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.DoesNotContain(result.UnscheduledTasks, u => u.DraftId == "D1");
        var task = Assert.Single(result.FinalTasks.Where(t => t.StageCode == "STAGE2"));
        Assert.True(task.PlannedStartTime >= Day,
            $"LT=0 时开工早于计划期起点：{task.PlannedStartTime:O}");
    }

    /// <summary>
    /// **链首段缺 WORK 窗 ⇒ 仍应未排**：推不动就证明不了前置完成时刻，
    /// **不得**假设 7×24 / 默认 8h 把 Task 排下去（与 A2 同口径）。
    /// </summary>
    [Fact]
    public async Task A1第二步_链首段无WORK窗_仍应未排不得假造时间()
    {
        var result = await _solver.SolveAsync(Build(
            opStages: new[] { "STAGE2" }, startStage: "STAGE1", withWorkWindow: false));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Contains(result.UnscheduledTasks, u => u.DraftId == "D1");
        Assert.Empty(result.FinalTasks);
    }

    /// <summary>
    /// **A/B 续排不得被推进**：`IsContinuation=true` 的起点是**执行进度事实**（5号位 交付），
    /// 不是可推导的工艺位置 ⇒ 一律不推进，保持既有未排（不猜、不改身份）。
    /// </summary>
    [Fact]
    public async Task A1第二步_续排需求_不得推进起点仍应未排()
    {
        var result = await _solver.SolveAsync(Build(
            opStages: new[] { "STAGE2" }, startStage: "STAGE1", isContinuation: true));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Contains(result.UnscheduledTasks, u => u.DraftId == "D1");
        Assert.Empty(result.FinalTasks);
    }

    /// <summary>
    /// **带 PI 身份的需求不得被推进**：PI 法定数量闸按 `(PI, 物料, StartStageCode)` 记账
    /// （`FormExecutionBatches` → `targetStage = demand.StartStageCode`）。
    /// 改起点会让数量记到**另一个 Stage 的账上** ⇒ 本轮不碰，保持既有未排。
    /// </summary>
    [Fact]
    public async Task A1第二步_带PI身份_不得推进起点仍应未排()
    {
        var result = await _solver.SolveAsync(Build(
            opStages: new[] { "STAGE2" }, startStage: "STAGE1",
            productionInstructionNo: "PI-2027-0001"));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Contains(result.UnscheduledTasks, u => u.DraftId == "D1");
        Assert.Empty(result.FinalTasks);
    }

    /// <summary>
    /// **链首段有多个无 OP Stage ⇒ 逐段累计**，不得只算第一段。
    /// STAGE1(7h) + STAGE1B(5h) 都在起点之后、首个有 OP 的 STAGE2 之前
    /// ⇒ 硬下界 = 12h（按 WORK 窗逐片推，本夹具窗口连续故等于墙钟 12h）。
    /// </summary>
    [Fact]
    public async Task A1第二步_链首连续两段LT_逐段累计不得只算首段()
    {
        var result = await _solver.SolveAsync(Build(
            opStages: new[] { "STAGE2" }, startStage: "STAGE1",
            chain: new[] { ("STAGE1", 10), ("STAGE1B", 15), ("STAGE2", 20) },
            leadTimes: new[] { ("STAGE1", 7m), ("STAGE1B", 5m), ("STAGE2", 3m) }));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.DoesNotContain(result.UnscheduledTasks, u => u.DraftId == "D1");
        var task = Assert.Single(result.FinalTasks.Where(t => t.StageCode == "STAGE2"));
        Assert.True(task.PlannedStartTime >= Day.AddHours(12),
            $"链首两段 7h+5h 未逐段累计：实际开工 {task.PlannedStartTime:O}");
    }

    /// <summary>
    /// **★ 半修探测（本组最重要的一条）**：交期压到 `PlanningStart + 1h`，
    /// 倒排天然会把首工序拉到 `Day` 附近 —— **早于链首 7h 前置完成时刻**。
    /// <para>若只落「推进起点」而**不落硬下界**（即当初被否掉的半修），
    /// 本例的 Task 会在 `Day` 开工 ⇒ **本断言必红**。故它是「下界真的生效」的**唯一直接证据**，
    /// 其余倒排/MIXED 例在宽交期下即使没有下界也可能碰巧通过。</para>
    /// <para>口径：宁可延到交期之后（如实产延期），**也不得跳过前置工艺时间**。</para>
    /// </summary>
    [Fact]
    public async Task A1第二步_倒排交期早于前置完成_仍不得早于链首LT下界()
    {
        var result = await _solver.SolveAsync(Build(
            opStages: new[] { "STAGE2" }, startStage: "STAGE1",
            direction: "BACKWARD", dueDayOffset: 0.0416667m));   // ≈ +1 小时

        Assert.True(result.Success, result.ErrorMessage);
        Assert.DoesNotContain(result.UnscheduledTasks, u => u.DraftId == "D1");
        var task = Assert.Single(result.FinalTasks.Where(t => t.StageCode == "STAGE2"));
        Assert.True(task.PlannedStartTime >= Day.AddHours(7),
            $"硬下界未生效（半修）：交期紧时开工 {task.PlannedStartTime:O}，早于链首前置完成 {Day.AddHours(7):O}");
    }

    /// <summary>
    /// **★ 有限产能资源工序：倒排也必须服从链首硬下界。**
    /// <para>与上一条（非资源）互补：资源分支本就有 `candidateStart &lt; materialEarliestTime` 闸，
    /// 本例验证**新下界确实流到了那里**。</para>
    /// <para>⚠ **交期刻意取 7h10min**（= 下界 7h + 本工序时长 10min）：倒排锚在交期
    /// ⇒ 无下界时候选开工 = 07:00 − 10min = **06:50 &lt; 07:00**，本例必红；
    /// 有下界时该资源被放弃 ⇒ 倒排失败 ⇒ MIXED 之外的 BACKWARD 直接未排。
    /// 故本例钉的是「**不得在 06:50 凭空开工**」，不是「一定排得上」。
    /// （先前用 +1 天交期时本例**摘掉下界仍绿**＝空绿，已按反证改正。）</para>
    /// <para>⚠ **如实登记的既有边界（本次不改）**：若交期**早于**下界，资源分支是
    /// 「放弃该资源 ⇒ 整条未排」，而非延后到交期之后（交期是硬锚，既有设计）。
    /// 非资源分支本次改为**夹取后照常起排**。两类处置的分叉是否应统一属**输出口径变更**，
    /// 已列入致 0号位 的件，**本轮不自行统一**。</para>
    /// </summary>
    [Fact]
    public async Task A1第二步_有限产能倒排_不得早于链首LT下界开工()
    {
        var result = await _solver.SolveAsync(Build(
            opStages: new[] { "STAGE2" }, startStage: "STAGE1",
            direction: "BACKWARD", dueDayOffset: 0.2986111m, withResource: true));   // ≈ +7h10min

        Assert.True(result.Success, result.ErrorMessage);
        Assert.DoesNotContain(result.FinalTasks, t => t.PlannedStartTime < Day.AddHours(7));
    }

    /// <summary>
    /// **★ Phase5 压实不得抹掉链首硬下界（FORWARD ＋ 有限产能）。**
    /// <para>历史教训（`RoutelessLeadTimePolicy` 立类注释逐字）：只改 Phase2 时，
    /// Phase2 把 STAGE3 排到 05:00，**Phase5 `CompactGaps` 又把它前拉回 01:00**。
    /// 链首段（From 空）对 `FindLegs` 不可见，且本需求首工序**无 Routing 前序 Task**
    /// ⇒ 压实的 floor 组装（物料/前序/子件/同PI/保序）**没有任何一项**含链首 LT。</para>
    /// <para>非资源 Task 不参与压实（`CompactGaps:2578` 跳过）、BACKWARD 需求不可移动
    /// ⇒ 前两条正排/倒排例**碰巧**测不到本洞。本例用 **FORWARD ＋ FINITE_RESOURCE ＋ 空闲日历**
    /// 让压实真有前拉空间：若下界未传递到 Phase5，Task 会被拉回 `PlanningStart` ⇒ 本例必红。</para>
    /// </summary>
    [Fact]
    public async Task A1第二步_Phase5压实不得抹掉链首下界_FORWARD有限产能()
    {
        var result = await _solver.SolveAsync(Build(
            opStages: new[] { "STAGE2" }, startStage: "STAGE1",
            direction: "FORWARD", withResource: true));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.DoesNotContain(result.UnscheduledTasks, u => u.DraftId == "D1");
        var task = Assert.Single(result.FinalTasks.Where(t => t.StageCode == "STAGE2"));
        Assert.True(task.PlannedStartTime >= Day.AddHours(7),
            $"Phase5 压实抹掉了链首下界：实际开工 {task.PlannedStartTime:O}，早于前置完成 {Day.AddHours(7):O}");
    }

    /// <summary>
    /// **★ 合批继承与链首下界（盘点结论的固定反例）。**
    /// <para>邻需求 D2 直接从 STAGE2 起排（无链首段）、先排，Task 落在 `PlanningStart`。
    /// 表面风险：D1（链首 STAGE1→STAGE2，7h LT）若并入 D2 这条更早的 Task，
    /// 合批保留 target 起点 ⇒ D1 份额会在 `PlanningStart` 即被生产＝跳过前置时间。</para>
    /// <para><b>实测＋代码核证结论：该风险结构性不可达。</b>合批候选闸 S29
    /// （`ScanMergeCandidateRange:12557`，**无开关、恒生效**）要求 `StartStageCode` 逐字相同：
    /// D1 起点 STAGE1 ≠ D2 起点 STAGE2 ⇒ **不合批**，D1 独立成 Task ≥ 链首完成时刻。
    /// 推广：A1 需求只能与**同起点**需求合批 ⇒ 共享同一链首段、同一头下界 ⇒ 目标 Task 本就 ≥ 头下界
    /// ⇒ 合批保留其起点不会违反。故合批守卫（`TryMergeDemandIntoTask:13695` 只比物料/子件下界）
    /// **无需**再加链首检查。本例钉住「邻需求先排时 D1 头下界仍成立、且不被跨起点合批拉早」。</para>
    /// </summary>
    [Fact]
    public async Task A1第二步_邻需求起点不同_S29不合批_D1链首下界仍成立()
    {
        var result = await _solver.SolveAsync(Build(
            opStages: new[] { "STAGE2" }, startStage: "STAGE1",
            direction: "FORWARD", withResource: true, withEarlierSibling: true));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.DoesNotContain(result.UnscheduledTasks, u => u.DraftId == "D1");

        // 承载 D1 份额的 Task：SourceDraftId==D1，或份额血缘里含 D1（D1 的 AllocationSequence=1）。
        var d1TaskIds = result.AllocationShares
            .Where(s => s.AllocationSequence == 1)
            .Select(s => s.FinalDraftId)
            .ToHashSet(StringComparer.Ordinal);
        var carriers = result.FinalTasks
            .Where(t => t.SourceDraftId == "D1" || d1TaskIds.Contains(t.FinalDraftId))
            .ToList();
        Assert.NotEmpty(carriers);   // D1 不得静默消失（U-003）
        Assert.All(carriers, t => Assert.True(t.PlannedStartTime >= Day.AddHours(7),
            $"合批把 D1 份额并入了更早的 Task：起点 {t.PlannedStartTime:O} 早于链首完成 {Day.AddHours(7):O}"));
    }

    /// <summary>
    /// **回归**：起点本身有 OP 时，**开工时刻必须与改前逐字一致**（仍从 `PlanningStart` 起）。
    /// 这条钉住「新硬下界不得泄漏到正常需求」——链首段只在起点无 OP 时才存在。
    /// </summary>
    [Fact]
    public async Task A1第二步回归_起点有OP_开工时刻不受新下界影响()
    {
        var result = await _solver.SolveAsync(Build(
            opStages: new[] { "STAGE1", "STAGE2" }, startStage: "STAGE1"));

        Assert.True(result.Success, result.ErrorMessage);
        var first = result.FinalTasks.OrderBy(t => t.PlannedStartTime).First();
        Assert.Equal(Day, first.PlannedStartTime);
    }
}
