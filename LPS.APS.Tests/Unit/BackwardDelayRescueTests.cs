using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using LPS.APS.Shared.Models;
using Xunit;
using RoutingOperation = LPS.APS.Core.Entities.APS.RoutingOperation;
using RoutingDependency = LPS.APS.Core.Entities.APS.RoutingDependency;
using OperationResourceEligibility = LPS.APS.Core.Entities.APS.OperationResourceEligibility;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **倒排延后救援**（0号位 裁决 v1.2 §4，已批准，2026-12-16）。
///
/// <para>裁决逐字：「客户交期是履约优化目标，不是允许违反硬约束的理由。原正常倒排结果保持；确因真实
/// 物料/依赖/日历等硬下界无法满足交期时，可对同一完整合法候选路径作有界正排/混合救援，输出真实延期日期，
/// 而不是仅因迟交转U。不能只平移单Task破坏完整链，不突破锁定/Firm、真实承诺、物料、资源资格、占用、日历、
/// 前后依赖等既冻边界；非资源工序保留标准时间/固定等待语义，不随意改WORK为ELAPSED。真实缺料、无合法资格
/// 或时间窗仍U。固定原倒排正常不变、迟交可合法完成、真实硬阻断/锁不破坏正反例后落码。」</para>
///
/// <para><b>根因</b>：方向分派（<c>PhaseTwoInitialScheduler.ScheduleDemandOperationsCore</c>）里纯 <c>BACKWARD</c>
/// 只调 <c>ScheduleBackward</c>，硬下界晚于交期 ⇒ <c>P2_NO_SLOT(倒排)</c> 转 U，**无正排兜底**；而 <c>MIXED</c>
/// 经 <c>RunBackwardThenForwardOnIsolation</c> 早已实现「倒排失败⇒按身份撤销残留⇒同一完整链正排救援⇒真实延期」。
/// 客户承诺（<c>CUSTOMER_COMMITMENT</c>）+ 交期紧 + 物料在计划起点 ⇒ 自决为纯 BACKWARD ⇒ 落进无救援分支。</para>
///
/// <para><b>落码</b>：纯 BACKWARD 分支复用既有 <c>RunBackwardThenForwardOnIsolation</c>（不新增机制）：
/// 倒排成功原样返回（原正常倒排结果不变）；失败才正排救援（真实缺料/无资格/无窗 ⇒ 正排同样失败 ⇒ 仍 U）。
/// 锁定锚点经自决恒为 FORWARD，不进本分支 ⇒ 锁不破坏。</para>
///
/// <para>本类：① 迟交可合法完成（AUTO 客户承诺真实路径 + 纯 BACKWARD 分支隔离，红→绿）；
/// ② MIXED 同场景已能救援（绿，证救援能力本就存在）；③ 原倒排正常不变（绿）；
/// ④ 真实无合法资格仍 U（绿）；⑤ 锁定锚点不被救援破坏（绿）。纯内存、不连库、不跑批。</para>
/// </summary>
public sealed class BackwardDelayRescueTests
{
    private static readonly DateTime Day = new(2026, 9, 1, 0, 0, 0);
    private const int MaterialId = 1;
    private const int DeptId = 100;
    private const string RouteCode = "RT";
    private const int PathId = 1;

    // ══════════════════════════════════════════════════════════
    // ① 迟交可合法完成：硬下界晚于交期 ⇒ 救援延期，而非仅因迟交转 U
    // ══════════════════════════════════════════════════════════

    /// <summary>
    /// **鉴别正例（红→绿）·真实生产路径**：AUTO + 客户承诺（CUSTOMER_COMMITMENT）+ 交期紧（due=+30min，
    /// 全链需 80min）+ 物料在计划起点 ⇒ 自决纯 BACKWARD。倒排从 due 反推 OP30 起点 = 30−60 = −30min &lt; 计划起点
    /// ⇒ 改前 P2_NO_SLOT(倒排) 转 U；改后同一完整链正排救援 ⇒ OP10[0,10]→OP20[10,20]→OP30[20,80]，
    /// 真实延期到 +80min（晚于 due +30min），不转 U。
    /// </summary>
    [Fact]
    public async Task 倒排救援_AUTO客户承诺_硬下界晚于交期_输出真实延期而非转U()
    {
        var result = await new FiniteCapacitySolver().SolveAsync(
            BuildChain(direction: "AUTO", anchorMinutes: 30, demandGoal: "CUSTOMER_COMMITMENT"));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Empty(result.UnscheduledTasks);
        Assert.Equal(3, result.FinalTasks.Count);

        var tasks = result.FinalTasks.ToDictionary(t => t.OperationCode);
        Assert.Equal(Day, tasks["OP10"].PlannedStartTime);
        Assert.Equal(Day.AddMinutes(10), tasks["OP10"].PlannedEndTime);
        Assert.Equal(Day.AddMinutes(10), tasks["OP20"].PlannedStartTime);
        Assert.Equal(Day.AddMinutes(20), tasks["OP20"].PlannedEndTime);
        Assert.Equal(Day.AddMinutes(20), tasks["OP30"].PlannedStartTime);
        Assert.Equal(Day.AddMinutes(80), tasks["OP30"].PlannedEndTime);   // 真实延期：晚于 due(+30)
        // 完整链不被破坏：三道工序都在，且前后依赖保持（OP20 不早于 OP10 完工、OP30 不早于 OP20 完工）。
        Assert.True(tasks["OP20"].PlannedStartTime >= tasks["OP10"].PlannedEndTime);
        Assert.True(tasks["OP30"].PlannedStartTime >= tasks["OP20"].PlannedEndTime);
    }

    /// <summary>
    /// **鉴别正例（红→绿）·分支隔离**：显式 BACKWARD + 同一紧交期 ⇒ 直接落纯倒排分支。
    /// 改前转 U；改后正排救援出真实延期（与 AUTO 客户承诺路径同结果）。
    /// </summary>
    [Fact]
    public async Task 倒排救援_纯BACKWARD_硬下界晚于交期_输出真实延期而非转U()
    {
        var result = await new FiniteCapacitySolver().SolveAsync(
            BuildChain(direction: "BACKWARD", anchorMinutes: 30, demandGoal: null));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Empty(result.UnscheduledTasks);
        Assert.Equal(3, result.FinalTasks.Count);
        var op30 = Assert.Single(result.FinalTasks.Where(t => t.OperationCode == "OP30"));
        Assert.Equal(Day.AddMinutes(80), op30.PlannedEndTime);   // 延期完成，不是 U
    }

    /// <summary>
    /// **对照（绿·救援能力本就存在）**：MIXED + 同一紧交期 ⇒ 经 RunBackwardThenForwardOnIsolation
    /// 倒排失败转正排，改前即已输出真实延期。与纯 BACKWARD 改前转 U 形成鉴别对照，证明缺口只在纯倒排分支。
    /// </summary>
    [Fact]
    public async Task 倒排救援_MIXED同场景_改前已能正排救援延期()
    {
        var result = await new FiniteCapacitySolver().SolveAsync(
            BuildChain(direction: "MIXED", anchorMinutes: 30, demandGoal: null));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Empty(result.UnscheduledTasks);
        Assert.Equal(3, result.FinalTasks.Count);
        var op30 = Assert.Single(result.FinalTasks.Where(t => t.OperationCode == "OP30"));
        Assert.Equal(Day.AddMinutes(80), op30.PlannedEndTime);
    }

    // ══════════════════════════════════════════════════════════
    // ② 原正常倒排结果保持
    // ══════════════════════════════════════════════════════════

    /// <summary>
    /// **原倒排正常不变（绿）**：BACKWARD + 交期宽松（due=+120min，全链 80min 装得下）⇒ 全链倒排成功，
    /// 时间逐位保持 OP10[40,50]→OP20[50,60]→OP30[60,120]（与 K07DirectionSolveTests ③ 同口径）。
    /// 救援只在倒排失败时触发，正常倒排成功路径不被改写。
    /// </summary>
    [Fact]
    public async Task 倒排救援_交期宽松_正常倒排结果逐位不变()
    {
        var result = await new FiniteCapacitySolver().SolveAsync(
            BuildChain(direction: "BACKWARD", anchorMinutes: 120, demandGoal: null));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Empty(result.UnscheduledTasks);
        Assert.Equal(3, result.FinalTasks.Count);

        var tasks = result.FinalTasks.ToDictionary(t => t.OperationCode);
        Assert.Equal(Day.AddMinutes(40), tasks["OP10"].PlannedStartTime);
        Assert.Equal(Day.AddMinutes(50), tasks["OP10"].PlannedEndTime);
        Assert.Equal(Day.AddMinutes(50), tasks["OP20"].PlannedStartTime);
        Assert.Equal(Day.AddMinutes(60), tasks["OP20"].PlannedEndTime);
        Assert.Equal(Day.AddMinutes(60), tasks["OP30"].PlannedStartTime);
        Assert.Equal(Day.AddMinutes(120), tasks["OP30"].PlannedEndTime);
    }

    // ══════════════════════════════════════════════════════════
    // ③ 真实硬阻断仍 U（无合法资格）
    // ══════════════════════════════════════════════════════════

    /// <summary>
    /// **真实硬阻断仍 U（绿）**：BACKWARD + 紧交期，但 OP30 无合格资源（资格行缺失）⇒ 倒排失败；
    /// 正排救援同样因 OP30 无资格 fail-closed ⇒ 整需求仍 U。证明救援不会把「无合法资格」假成功。
    /// </summary>
    [Fact]
    public async Task 倒排救援_无合法资格_真实硬阻断仍U()
    {
        var result = await new FiniteCapacitySolver().SolveAsync(
            BuildChain(direction: "BACKWARD", anchorMinutes: 30, demandGoal: null, dropEligibilityForOp: "OP30"));

        Assert.Contains(result.UnscheduledTasks, u => u.DraftId == "A");
        Assert.DoesNotContain(result.FinalTasks, t => t.OperationCode == "OP30");
    }

    // ══════════════════════════════════════════════════════════
    // ④ 锁定/Firm 不破坏
    // ══════════════════════════════════════════════════════════

    /// <summary>
    /// **锁不破坏（绿）**：AUTO + 客户承诺 + 紧交期，但工序被 DISPATCHED_IMMOVABLE 锁定在 [+8h,+9h]。
    /// 锁定锚点是硬事实 ⇒ 自决恒为 FORWARD（不进倒排救援分支）⇒ 任务原地继承锁定位置，不被救援平移。
    /// </summary>
    [Fact]
    public async Task 倒排救援_锁定锚点_救援不破坏锁定位置()
    {
        var result = await new FiniteCapacitySolver().SolveAsync(BuildLocked());

        Assert.True(result.Success, result.ErrorMessage);
        var task = Assert.Single(result.FinalTasks);
        Assert.Equal(Day.AddHours(8), task.PlannedStartTime);   // 锁定位置原样继承
        Assert.Equal(Day.AddHours(9), task.PlannedEndTime);
    }

    /// <summary>
    /// **部分倒排残留不破坏占用（绿）**：BACKWARD + due=+65min ⇒ 倒排末道 OP30(60min) 先成功落 [5,65]、
    /// 上一道 OP20(10min) 反推起点 5−10=−5 &lt; 计划起点失败 ⇒ 整需求 P2 转 U，但 OP30 已写占用（幽灵残留）。
    /// Phase4 正排救援须从**干净占用**重建（按已落定 FinalTask，不含失败需求残留）⇒ 完整链 OP10[0,10]→
    /// OP20[10,20]→OP30[20,80]，OP30 不被幽灵占用推到 65 之后。证明救援不破坏占用既冻边界、不只平移单 Task。
    /// </summary>
    [Fact]
    public async Task 倒排救援_部分倒排残留_正排从干净占用重建完整链()
    {
        var result = await new FiniteCapacitySolver().SolveAsync(
            BuildChain(direction: "BACKWARD", anchorMinutes: 65, demandGoal: null));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Empty(result.UnscheduledTasks);
        Assert.Equal(3, result.FinalTasks.Count);

        var tasks = result.FinalTasks.ToDictionary(t => t.OperationCode);
        Assert.Equal(Day, tasks["OP10"].PlannedStartTime);
        Assert.Equal(Day.AddMinutes(10), tasks["OP10"].PlannedEndTime);
        Assert.Equal(Day.AddMinutes(10), tasks["OP20"].PlannedStartTime);
        Assert.Equal(Day.AddMinutes(20), tasks["OP20"].PlannedEndTime);
        Assert.Equal(Day.AddMinutes(20), tasks["OP30"].PlannedStartTime);
        Assert.Equal(Day.AddMinutes(80), tasks["OP30"].PlannedEndTime);   // 幽灵未清 ⇒ 会被推到 65 之后
        // 同资源不叠压：OP30 独占 r3，完整链前后依赖保持。
        Assert.True(tasks["OP30"].PlannedStartTime >= tasks["OP20"].PlannedEndTime);
    }

    /// <summary>
    /// **非资源工序语义不破坏（绿）**：链 OP10(r1,FINITE_RESOURCE,60min) → OP20(WAIT_ONLY,固定等待10min)，
    /// due=+30min ⇒ 倒排 OP10 反推起点 20−60=−40 &lt; 计划起点失败 ⇒ P2 转 U ⇒ Phase4 正排救援。
    /// 救援后 OP20 仍是非资源 Task：ResourceId=NULL、TaskType=PRODUCTION（**不被改成 ELAPSED**）、
    /// 固定等待 10min（WAIT_ONLY ×1，不乘件数）、紧接 OP10 完工 [60,70]。证明救援保留标准时间/固定等待语义。
    /// </summary>
    [Fact]
    public async Task 倒排救援_含WAIT_ONLY工序_保留固定等待语义不改ELAPSED()
    {
        var result = await new FiniteCapacitySolver().SolveAsync(BuildResourceThenWait(anchorMinutes: 30));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Empty(result.UnscheduledTasks);
        Assert.Equal(2, result.FinalTasks.Count);

        var op10 = Assert.Single(result.FinalTasks.Where(t => t.OperationCode == "OP10"));
        var op20 = Assert.Single(result.FinalTasks.Where(t => t.OperationCode == "OP20"));
        Assert.Equal(Day, op10.PlannedStartTime);
        Assert.Equal(Day.AddMinutes(60), op10.PlannedEndTime);
        // 非资源等待工序：不占资源、PRODUCTION 类型、固定 10min、紧接 OP10 完工。
        Assert.Null(op20.ResourceId);
        Assert.Equal("PRODUCTION", op20.TaskType);
        Assert.Equal(10m, op20.EffectiveProcessMinutes);   // WAIT_ONLY ×1，不乘件数
        Assert.Equal(Day.AddMinutes(60), op20.PlannedStartTime);
        Assert.Equal(Day.AddMinutes(70), op20.PlannedEndTime);
    }

    // ─────────────────────────── 夹具 ───────────────────────────

    /// <summary>
    /// 两工序链 OP10(r1,FINITE_RESOURCE,60min,STAGE1) → OP20(WAIT_ONLY,固定等待10min,STAGE2)，qty1。
    /// 物料在计划起点足量；日历 r1 全程可用。due=+30min ⇒ 倒排资源工序 OP10 装不下 ⇒ 触发正排救援。
    /// </summary>
    private static DomainSolveRequest BuildResourceThenWait(int anchorMinutes, string direction = "BACKWARD")
    {
        const decimal Qty = 1m;
        return new DomainSolveRequest
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = Day,
            PlanningEnd = Day.AddDays(90),
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new()
                {
                    LogicalDemandKey = "A", PlanVersionId = 1L, DomainKey = "DOMAIN",
                    AllocationSequence = 1, DemandKey = "A",
                    MaterialId = MaterialId, FactoryId = 1,
                    StartStageCode = "STAGE1",
                    NetOutputQty = Qty, PlannedProcessQty = Qty,
                    RequiredAvailableTime = Day.AddMinutes(anchorMinutes),
                    DemandSequence = 1,
                    RouteCode = RouteCode, PathId = PathId,
                    QuantityAuthority = QuantityAuthorityValues.None
                }
            },
            RoutingOperations = new List<RoutingOperation>
            {
                new()
                {
                    MaterialId = MaterialId, ProductionDepartmentId = DeptId, RouteCode = RouteCode, PathId = PathId,
                    OperationCode = "OP10", StageCode = "STAGE1",
                    StandardDuration = 60m * 60m, OperationPlanningMode = "FINITE_RESOURCE"
                },
                new()
                {
                    MaterialId = MaterialId, ProductionDepartmentId = DeptId, RouteCode = RouteCode, PathId = PathId,
                    OperationCode = "OP20", StageCode = "STAGE2",
                    StandardDuration = 10m * 60m, OperationPlanningMode = "WAIT_ONLY"
                }
            },
            RoutingDependencies = new List<RoutingDependency>
            {
                new()
                {
                    MaterialId = MaterialId, ProductionDepartmentId = DeptId, RouteCode = RouteCode, PathId = PathId,
                    FromOperationCode = "OP10", ToOperationCode = "OP20",
                    DependencyType = "ES", LagTime = 0m, IsActive = true
                }
            },
            OperationResourceEligibility = new List<OperationResourceEligibility>
            {
                new()
                {
                    MaterialId = MaterialId, ProductionDepartmentId = DeptId, RouteCode = RouteCode, PathId = PathId,
                    OperationCode = "OP10", ResourceId = 1, Priority = 1, CapacityFactor = 1m
                }
            },
            MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = MaterialId, StageCode = "STAGE1", ProductionDepartmentId = DeptId },
                new() { MaterialId = MaterialId, StageCode = "STAGE2", ProductionDepartmentId = DeptId }
            },
            ExecutionConstraints = Array.Empty<ExecutionConstraint>(),
            Resources = new List<ResourceDefinition>
            {
                new() { ResourceId = 1, ResourceCode = "R1", FactoryCode = "F1", Capacity = 1m }
            },
            CalendarSlots = new List<ResourceCalendarSlot>
            {
                new() { ResourceId = 1, Start = Day, End = Day.AddDays(30), IsAvailable = true }
            },
            MaterialConstraints = new List<MaterialAvailabilitySlice>
            {
                new() { AllocationSequence = 1, MaterialId = MaterialId, FactoryId = 1, Quantity = 1000m, AvailableTime = Day }
            },
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters
                {
                    SchedulingDirection = direction, AllowMerge = false, AllowSplit = false
                },
                BatchPolicies = TestBatchPolicy.Permissive(MaterialId, DeptId, allowMerge: false, allowSplit: false),
                SetupTransitionRules = Array.Empty<SetupTransitionRuleSnapshot>()
            }
        };
    }

    /// <summary>
    /// 三工序串行链 OP10(r1,10min,STAGE1) → OP20(r2,10min,STAGE2) → OP30(r3,60min,STAGE3)，全链 80min。
    /// 物料在计划起点足量（下界=计划起点，无「物料晚」正排信号）；日历三资源全程可用。
    /// <paramref name="anchorMinutes"/> = 交期（due）距计划起点的分钟数；30 ⇒ 倒排装不下（硬下界晚于交期），
    /// 120 ⇒ 全链倒排成功。<paramref name="dropEligibilityForOp"/> 非空 ⇒ 删该工序资格行（真实无资格硬阻断）。
    /// </summary>
    private static DomainSolveRequest BuildChain(
        string direction, int anchorMinutes, string? demandGoal, string? dropEligibilityForOp = null)
    {
        const decimal Qty = 1m;
        var ops = new[]
        {
            (Stage: "STAGE1", Op: "OP10", Res: 1, Min: 10m),
            (Stage: "STAGE2", Op: "OP20", Res: 2, Min: 10m),
            (Stage: "STAGE3", Op: "OP30", Res: 3, Min: 60m)
        };

        var routingOps = ops.Select(o => new RoutingOperation
        {
            MaterialId = MaterialId, ProductionDepartmentId = DeptId,
            RouteCode = RouteCode, PathId = PathId,
            OperationCode = o.Op, StageCode = o.Stage,
            StandardDuration = o.Min * 60m,   // 秒/件 × qty1 ⇒ o.Min 分钟
            OperationPlanningMode = "FINITE_RESOURCE"
        }).ToList();

        var elig = ops.Where(o => o.Op != dropEligibilityForOp).Select(o => new OperationResourceEligibility
        {
            MaterialId = MaterialId, ProductionDepartmentId = DeptId,
            RouteCode = RouteCode, PathId = PathId,
            OperationCode = o.Op, ResourceId = o.Res, Priority = 1, CapacityFactor = 1m
        }).ToList();

        var deps = new[] { ("OP10", "OP20"), ("OP20", "OP30") }.Select(d => new RoutingDependency
        {
            MaterialId = MaterialId, ProductionDepartmentId = DeptId,
            RouteCode = RouteCode, PathId = PathId,
            FromOperationCode = d.Item1, ToOperationCode = d.Item2,
            DependencyType = "ES", LagTime = 0m, IsActive = true
        }).ToList();

        return new DomainSolveRequest
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = Day,
            PlanningEnd = Day.AddDays(90),
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new()
                {
                    LogicalDemandKey = "A", PlanVersionId = 1L, DomainKey = "DOMAIN",
                    AllocationSequence = 1, DemandKey = "A",
                    MaterialId = MaterialId, FactoryId = 1,
                    StartStageCode = "STAGE1",
                    NetOutputQty = Qty, PlannedProcessQty = Qty,
                    RequiredAvailableTime = Day.AddMinutes(anchorMinutes),
                    DemandSequence = 1,
                    RouteCode = RouteCode, PathId = PathId,
                    DemandGoal = demandGoal,
                    QuantityAuthority = QuantityAuthorityValues.None
                }
            },
            RoutingOperations = routingOps,
            RoutingDependencies = deps,
            OperationResourceEligibility = elig,
            MaterialStageDepartmentContexts = ops.Select(o => new MaterialStageDepartmentContextDto
            {
                MaterialId = MaterialId, StageCode = o.Stage, ProductionDepartmentId = DeptId
            }).ToList(),
            ExecutionConstraints = Array.Empty<ExecutionConstraint>(),
            Resources = new[] { 1, 2, 3 }.Select(rid => new ResourceDefinition
            {
                ResourceId = rid, ResourceCode = $"R{rid}", FactoryCode = "F1", Capacity = 1m
            }).ToList(),
            CalendarSlots = new[] { 1, 2, 3 }.Select(rid => new ResourceCalendarSlot
            {
                ResourceId = rid, Start = Day, End = Day.AddDays(30), IsAvailable = true
            }).ToList(),
            MaterialConstraints = new List<MaterialAvailabilitySlice>
            {
                new() { AllocationSequence = 1, MaterialId = MaterialId, FactoryId = 1, Quantity = 1000m, AvailableTime = Day }
            },
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters
                {
                    SchedulingDirection = direction, AllowMerge = false, AllowSplit = false
                },
                BatchPolicies = TestBatchPolicy.Permissive(MaterialId, DeptId, allowMerge: false, allowSplit: false),
                SetupTransitionRules = Array.Empty<SetupTransitionRuleSnapshot>()
            }
        };
    }

    /// <summary>
    /// 单工序需求被 DISPATCHED_IMMOVABLE 全量锁定在 [+8h,+9h]（qty60，1min/件 ⇒ 60min）。
    /// AUTO + 客户承诺 + 紧交期（due=+30min，远早于锁定起点）⇒ 锁定锚点硬优先 ⇒ 自决 FORWARD ⇒ 原地继承。
    /// </summary>
    private static DomainSolveRequest BuildLocked()
    {
        const int ResourceId = 1;
        const string Stage = "STAGE1";
        const string OpCode = "OP10";
        const decimal Qty = 60m;

        return new DomainSolveRequest
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = Day,
            PlanningEnd = Day.AddDays(90),
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new()
                {
                    LogicalDemandKey = "A", PlanVersionId = 1L, DomainKey = "DOMAIN",
                    AllocationSequence = 1, DemandKey = "A",
                    MaterialId = MaterialId, FactoryId = 1,
                    StartStageCode = Stage,
                    NetOutputQty = Qty, PlannedProcessQty = Qty,
                    RequiredAvailableTime = Day.AddMinutes(30),
                    DemandSequence = 1,
                    RouteCode = RouteCode, PathId = PathId,
                    DemandGoal = "CUSTOMER_COMMITMENT",
                    QuantityAuthority = QuantityAuthorityValues.None
                }
            },
            RoutingOperations = new List<RoutingOperation>
            {
                new()
                {
                    MaterialId = MaterialId, ProductionDepartmentId = DeptId, RouteCode = RouteCode, PathId = PathId,
                    OperationCode = OpCode, StageCode = Stage,
                    StandardDuration = 60m,   // 秒/件 × qty60 ⇒ 60min
                    OperationPlanningMode = "FINITE_RESOURCE"
                }
            },
            OperationResourceEligibility = new List<OperationResourceEligibility>
            {
                new()
                {
                    MaterialId = MaterialId, ProductionDepartmentId = DeptId, RouteCode = RouteCode, PathId = PathId,
                    OperationCode = OpCode, ResourceId = ResourceId, Priority = 1, CapacityFactor = 1m
                }
            },
            MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = MaterialId, StageCode = Stage, ProductionDepartmentId = DeptId }
            },
            Resources = new List<ResourceDefinition>
            {
                new() { ResourceId = ResourceId, ResourceCode = "R1", FactoryCode = "F1", Capacity = 1m }
            },
            CalendarSlots = new List<ResourceCalendarSlot>
            {
                new() { ResourceId = ResourceId, Start = Day, End = Day.AddDays(30), IsAvailable = true }
            },
            ExecutionConstraints = new List<ExecutionConstraint>
            {
                new()
                {
                    DraftId = "A", ResourceId = ResourceId,
                    LockedStart = Day.AddHours(8), LockedEnd = Day.AddHours(9),
                    ConstraintType = "DISPATCHED_IMMOVABLE",
                    StageCode = Stage, OperationCode = OpCode,
                    LockedQuantity = Qty, LockedNetOutputQty = Qty, LockedPlannedProcessQty = Qty
                }
            },
            MaterialConstraints = new List<MaterialAvailabilitySlice>
            {
                new() { AllocationSequence = 1, MaterialId = MaterialId, FactoryId = 1, Quantity = 1000m, AvailableTime = Day }
            },
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters
                {
                    SchedulingDirection = "AUTO", AllowMerge = false, AllowSplit = false
                },
                BatchPolicies = TestBatchPolicy.Permissive(MaterialId, DeptId, allowMerge: false, allowSplit: false),
                SetupTransitionRules = Array.Empty<SetupTransitionRuleSnapshot>()
            }
        };
    }
}