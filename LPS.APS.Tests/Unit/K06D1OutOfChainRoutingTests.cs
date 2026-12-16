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
/// **2026-12-16 D1：251 裁空中 B 类 116 条的「真实形状」固定反例（1号位 自建，不改他人测试）。**
///
/// <para>此前 `K06D1TrimmedEmptyRoutelessTests.不借链外工序_…` 用的是**两段链 + 同厂 OTHER 段**的合成夹具，
/// 与实测真实形状**不同**，故那一例不能宣称覆盖这 116 条。本类按
/// `13_D1_裁空251逐条分类.tsv` 的**实测形状**重建：</para>
///
/// <list type="bullet">
/// <item>权威绑定链**只有一段**，且**就是起点**：CN6_MACH 90 条 / TJ_OUTS 18 条 / SH_MACH 8 条；</item>
/// <item>该物料的工序行**全部在别的厂的 Stage**：TJ_MACH 111 / BJ_MACH 3 / CN_MACH 2；</item>
/// <item>即「链内合法无 OP ＋ 链外有 OP」，涉及 93 个物料。</item>
/// </list>
///
/// <para><b>争点</b>：`IsRoutelessTimingOnly` 条件③（`PhaseTwoInitialScheduler.cs:417`）用的是
/// `constraints.MaterialsWithRoutingInput` —— 该集合在 `PhaseOneConstraintBuilder.cs:1314` 由
/// **部门锁定后**的工序行建立（调用点 `:108` 传 `lockedOperations`），**未按权威链裁剪**。
/// 故「工序行全在链外」的物料仍可能命中③ ⇒ 不走只计时。
/// 而 v1.9 §1 D1 明文「**合法无 OP 按 Stage WORK LT**」。本类用实测形状把该争点钉成可执行反例。</para>
///
/// <para>⚠ 只调公开入口 `FiniteCapacitySolver.SolveAsync`，纯内存、不触库、不读写文件。
/// 同时带**反向保护**：链外工序**不得**被借来产 Task（不得跨厂冒排）。</para>
/// </summary>
public sealed class K06D1OutOfChainRoutingTests
{
    private static readonly DateTime Day = new(2027, 1, 11, 0, 0, 0);
    private const int M = 1;
    private const int DeptIn = 100;      // 链内 Stage 的部门
    private const int DeptOut = 200;     // 链外 Stage 的部门（别厂）

    private readonly FiniteCapacitySolver _solver = new();

    private static RoutingOperation Op(string stage, string op, int dept)
        => new()
        {
            MaterialId = M, ProductionDepartmentId = dept, RouteCode = "RT", PathId = 1,
            StageCode = stage, OperationCode = op, OperationName = op,
            OperationPlanningMode = "UNCONSTRAINED", StandardDuration = 60m
        };

    /// <summary>
    /// 实测形状夹具：**单段链** <paramref name="chainStage"/>（=起点），
    /// 工序行只放在**链外**的 <paramref name="opStage"/>（别部门）。
    /// </summary>
    private static DomainSolveRequest Build(
        string chainStage = "CN6_MACH",
        string opStage = "TJ_MACH",
        decimal chainLtHours = 8m,
        bool withChainLt = true,
        bool withWorkWindow = true,
        bool withChainMsdc = true,
        bool withOpMsdc = true,
        bool chainHasOps = false,
        bool isLeadTimeOnly = false,
        bool withFactoryWindow = true,
        bool useNewContract = false,
        int demandFactory = 1,
        int stageFactory = 1,
        bool withSiblingAtOpStage = false)
    {
        // ★ 真实运行里同一物料**还有别的需求**从工序所在 Stage 起排；
        //   `BuildRoutingGraphs` 是**物料级**的，图会被那些需求建出来并共享。
        //   本开关复刻该条件（单需求夹具复现不出 116 条的未排，这是最可能的缺项）。
        var demands = new List<LogicalProductionDemand>
        {
            new()
            {
                LogicalDemandKey = "D1", PlanVersionId = 1, DomainKey = "D",
                AllocationSequence = 1, DemandKey = "D1",
                MaterialId = M, FactoryId = demandFactory,
                StartStageCode = chainStage, StartOperationCode = null,
                NetOutputQty = 10m, PlannedProcessQty = 10m,
                RequiredAvailableTime = Day.AddDays(20),
                RouteCode = null, PathId = null
            }
        };
        if (withSiblingAtOpStage)
        {
            demands.Add(new LogicalProductionDemand
            {
                LogicalDemandKey = "D2", PlanVersionId = 1, DomainKey = "D",
                AllocationSequence = 2, DemandKey = "D2",
                MaterialId = M, FactoryId = stageFactory,
                StartStageCode = opStage, StartOperationCode = null,
                NetOutputQty = 10m, PlannedProcessQty = 10m,
                RequiredAvailableTime = Day.AddDays(20),
                RouteCode = null, PathId = null
            });
        }

        var ops = new List<RoutingOperation>();
        if (chainHasOps)
        {
            ops.Add(Op(chainStage, "OP_IN", DeptIn));
        }
        else
        {
            // 链外工序：别部门，但**部门上下文齐全** ⇒ 不会被部门锁定剔掉
            ops.Add(Op(opStage, "OP_OUT", DeptOut));
        }

        var msdc = new List<MaterialStageDepartmentContextDto>();
        if (withChainMsdc)
        {
            msdc.Add(new MaterialStageDepartmentContextDto
            {
                MaterialId = M, StageCode = chainStage, ProductionDepartmentId = DeptIn
            });
        }
        if (withOpMsdc && !chainHasOps)
        {
            msdc.Add(new MaterialStageDepartmentContextDto
            {
                MaterialId = M, StageCode = opStage, ProductionDepartmentId = DeptOut
            });
        }

        var lts = new List<StageLeadTimeFact>();
        if (withSiblingAtOpStage)
        {
            // 让兄弟需求 D2 自身可排，排除「D2 失败连带」这一干扰因素
            lts.Add(new StageLeadTimeFact
            {
                MaterialId = M, StageCode = opStage,
                LeadTimeHours = 1m, MatchLevel = "DEPT_EXACT"
            });
        }
        if (withChainLt)
        {
            lts.Add(new StageLeadTimeFact
            {
                MaterialId = M, StageCode = chainStage,
                LeadTimeHours = chainLtHours, MatchLevel = "DEPT_EXACT",
                IsLeadTimeOnly = isLeadTimeOnly
            });
        }

        // ⚠ v1.9 §5 明文：`IsLeadTimeOnly=true` 取**实际 Stage 执行厂的厂级行**
        //   （`DepartmentId=null`），不是部门级。故 LT-only 夹具必须给厂级窗，
        //   否则「无合法 WORK 窗 ⇒ 未排」是**正确行为**，不是缺陷（首版夹具漏了，已自纠）。
        var winList = new List<DepartmentWorkWindow>();
        if (withWorkWindow)
        {
            winList.Add(new DepartmentWorkWindow
            {
                FactoryId = stageFactory, DepartmentId = DeptIn, Start = Day, End = Day.AddYears(100)
            });
            winList.Add(new DepartmentWorkWindow
            {
                FactoryId = stageFactory, DepartmentId = DeptOut, Start = Day, End = Day.AddYears(100)
            });
            if (isLeadTimeOnly && withFactoryWindow)
            {
                // 厂级行按**实际 Stage 执行厂**给，不是 Demand 厂（v1.9「不能由Demand厂猜执行厂」）
                winList.Add(new DepartmentWorkWindow
                {
                    FactoryId = stageFactory, DepartmentId = null, Start = Day, End = Day.AddYears(100)
                });
            }
        }
        var windows = winList.ToArray();

        // 新契约：链目录 + 逐需求绑定（真实取源）。兄弟需求绑到**工序所在 Stage** 的链。
        var chainDefs = new List<StageChainDefinition>();
        var bindings = new List<DemandStageChainBinding>();
        if (useNewContract)
        {
            chainDefs.Add(new StageChainDefinition
            {
                ChainRefId = "ROOT:10:" + chainStage,
                StageScopeType = "ROOT",
                ChainSignature = "10:" + chainStage,
                Stages = new List<StageSequenceStep>
                {
                    new()
                    {
                        StageCode = chainStage, StageSeq = 10,
                        StageFactoryCode = "F" + stageFactory, StageFactoryId = stageFactory
                    }
                }
            });
            bindings.Add(new DemandStageChainBinding
            {
                LogicalDemandKey = "D1",
                BindingKey = "ROOT|BOM1|-|1",
                ChainRefId = "ROOT:10:" + chainStage,
                StageScopeType = "ROOT",
                AllocationSequence = 1,
                Status = StageChainBindingStatus.Resolved,
                CandidateChainSignatures = new[] { "10:" + chainStage },
                CandidateChainCount = 1
            });
            if (withSiblingAtOpStage)
            {
                chainDefs.Add(new StageChainDefinition
                {
                    ChainRefId = "ROOT:10:" + opStage,
                    StageScopeType = "ROOT",
                    ChainSignature = "10:" + opStage,
                    Stages = new List<StageSequenceStep>
                    {
                        new()
                        {
                            StageCode = opStage, StageSeq = 10,
                            StageFactoryCode = "F" + stageFactory, StageFactoryId = stageFactory
                        }
                    }
                });
                bindings.Add(new DemandStageChainBinding
                {
                    LogicalDemandKey = "D2",
                    BindingKey = "ROOT|BOM1|-|2",
                    ChainRefId = "ROOT:10:" + opStage,
                    StageScopeType = "ROOT",
                    AllocationSequence = 2,
                    Status = StageChainBindingStatus.Resolved,
                    CandidateChainSignatures = new[] { "10:" + opStage },
                    CandidateChainCount = 1
                });
            }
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
            OperationResourceEligibility = new List<OperationResourceEligibility>(),
            MaterialStageDepartmentContexts = msdc,
            DepartmentWorkWindows = windows,
            StageLeadTimes = lts,
            StageSequenceChains = new List<StageSequenceChain>
            {
                new()
                {
                    MaterialId = M,
                    Stages = new List<StageSequenceStep>
                    {
                        new()
                        {
                            StageCode = chainStage, StageSeq = 10,
                            StageFactoryCode = "F" + stageFactory, StageFactoryId = stageFactory
                        }
                    }
                }
            },
            // ★ 真实运行走**新契约**（StageChainDefinitions + DemandStageChainBindings 均非空
            //   ⇒ HasNewContract=true ⇒ **不回落**物料级 StageSequenceChains）。
            //   首版夹具只给旧链，与真实取源不同源，故不能宣称覆盖那 116 条。
            StageChainDefinitions = chainDefs,
            DemandStageChainBindings = bindings,
            ExecutionConstraints = Array.Empty<ExecutionConstraint>(),
            Resources = new List<ResourceDefinition>(),
            CalendarSlots = new List<ResourceCalendarSlot>(),
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters
                {
                    SchedulingDirection = "FORWARD", AllowMerge = true, AllowSplit = false
                },
                BatchPolicies = new[]
                {
                    new BatchPolicyRuleSnapshot
                    {
                        MaterialId = M, ProductionDepartmentId = DeptIn,
                        MinExecutionBatchQty = null, MaxExecutionBatchQty = null,
                        AllowSplit = false, AllowMerge = true
                    },
                    new BatchPolicyRuleSnapshot
                    {
                        MaterialId = M, ProductionDepartmentId = DeptOut,
                        MinExecutionBatchQty = null, MaxExecutionBatchQty = null,
                        AllowSplit = false, AllowMerge = true
                    }
                },
                SetupTransitionRules = Array.Empty<SetupTransitionRuleSnapshot>()
            }
        };
    }

    /// <summary>
    /// **「合法只计时成功」的充分断言**（不能只看「不在未排表里」）。
    ///
    /// <para>⚠ 只断言「无 U ＋ 无 Task」是**不充分**的：需求被**静默丢弃**时两条也同时成立，
    /// 那违反 U-003「不得丢数」，比未排更坏。故必须同时验：
    /// ① `DemandCompletions` 里有本需求（终态有登记）；
    /// ② `StageTimings` 非空且含该段（真的计了时）；
    /// ③ `CompletionTimeCertain == true`（时间可信，不是不可信占位）；
    /// ④ `CompletionTime` 严格晚于开工（LT 真的被累加，不是 0）。</para>
    /// </summary>
    private static void AssertLegitTimingOnly(DomainSolveResult result, string stage, decimal hours)
    {
        var dc = Assert.Single(result.DemandCompletions.Where(c => c.LogicalDemandKey == "D1"));
        Assert.NotEmpty(dc.StageTimings);
        Assert.Contains(dc.StageTimings, s => s.StageCode == stage);
        Assert.True(dc.CompletionTimeCertain == true,
            $"完成时间被标不可信：{dc.CompletionTimeCertain}");
        if (hours > 0m)
        {
            Assert.True(dc.CompletionTime > Day,
                $"LT {hours}h 未累加：完成 {dc.CompletionTime:O}");
        }
    }

    // ══════════════════════════════════════════════════════════
    // 一、真实形状：链内合法无 OP ＋ 链外有 OP
    // ══════════════════════════════════════════════════════════

    /// <summary>
    /// **B 真实形状核心**：单段链＝起点、链内合法无 OP 且 LT/WORK 窗/部门齐全，工序行全在链外
    /// ⇒ 按 v1.9「合法无 OP 按 Stage WORK LT」应**只计时成功，不得计未排**。
    /// <para>若本例红：证明条件③（`MaterialsWithRoutingInput` 未按链裁剪）把
    /// 「工序行全在链外」误当成「我方 BuildRoutingGraphs 缺陷」，实测 B 类 116 条即此形状。</para>
    /// </summary>
    [Fact]
    public async Task B真实形状_单段链内合法无OP_应只计时不计未排()
    {
        var result = await _solver.SolveAsync(Build());

        Assert.True(result.Success, result.ErrorMessage);
        Assert.DoesNotContain(result.UnscheduledTasks, u => u.DraftId == "D1");
        AssertLegitTimingOnly(result, "CN6_MACH", 8m);
    }

    /// <summary>
    /// **反向硬保护**：链外别部门工序**绝不得**被借来产 Task。
    /// 无论上面哪条成立，这条都必须绿 —— 否则就是跨厂冒排（比未排更坏）。
    /// </summary>
    [Fact]
    public async Task B反向保护_不得借链外工序产Task()
    {
        var result = await _solver.SolveAsync(Build());

        Assert.True(result.Success, result.ErrorMessage);
        Assert.DoesNotContain(result.FinalTasks, t => t.StageCode == "TJ_MACH");
        Assert.Empty(result.FinalTasks);
    }

    /// <summary>
    /// **实测主形态**：`IsLeadTimeOnly=true`（16,201 复算里 16,166 条全属此形态，
    /// 用**厂级** WORK 窗）＋ 链外有 OP ⇒ 同样应只计时成功。
    /// </summary>
    [Fact]
    public async Task B真实形状_LTonly厂级窗_链外有OP_应只计时不计未排()
    {
        var result = await _solver.SolveAsync(Build(isLeadTimeOnly: true));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.DoesNotContain(result.UnscheduledTasks, u => u.DraftId == "D1");
        Assert.Empty(result.FinalTasks);
        AssertLegitTimingOnly(result, "CN6_MACH", 8m);
    }

    /// <summary>
    /// **真实缺配（B 类最可能的真因）**：`IsLeadTimeOnly=true` 但本次只装了**部门级**窗、
    /// **没有厂级行**（`DepartmentId=null`）⇒ 按 v1.9「LT-only 取厂级行」属**真实缺窗**，
    /// 应局部未排，**不得**退而用部门级窗或自然时间凑。
    /// <para>本例钉住「缺厂级行不得放行」，与上一条 LT-only 正例配对，
    /// 两者共同把「LT-only 到底该取哪套窗」钉死。</para>
    /// </summary>
    [Fact]
    public async Task B_LTonly但只有部门级窗无厂级行_仍应未排()
    {
        var result = await _solver.SolveAsync(
            Build(isLeadTimeOnly: true, withFactoryWindow: false));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Contains(result.UnscheduledTasks, u => u.DraftId == "D1");
    }

    // ══════════════════════════════════════════════════════════
    // 二、真实缺配 ⇒ 仍应未排（防修复放宽过头）
    // ══════════════════════════════════════════════════════════

    /// <summary>链内段**缺 LT** ⇒ 仍应未排（不得局部编时间）。</summary>
    [Fact]
    public async Task B_链内段缺LT_仍应未排()
    {
        var result = await _solver.SolveAsync(Build(withChainLt: false));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Contains(result.UnscheduledTasks, u => u.DraftId == "D1");
    }

    /// <summary>**无 WORK 窗** ⇒ 仍应未排（不得假造时间、不得补 8h/7×24）。</summary>
    [Fact]
    public async Task B_无WORK窗_仍应未排()
    {
        var result = await _solver.SolveAsync(Build(withWorkWindow: false));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Contains(result.UnscheduledTasks, u => u.DraftId == "D1");
    }

    /// <summary>链内段**缺部门上下文** ⇒ 仍应未排（不得由 Demand 厂猜执行厂）。</summary>
    [Fact]
    public async Task B_链内段缺MSDC_仍应未排()
    {
        var result = await _solver.SolveAsync(Build(withChainMsdc: false));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Contains(result.UnscheduledTasks, u => u.DraftId == "D1");
    }

    /// <summary>合法 **0 小时** LT ⇒ 直接完成，无须日历（v1.9 §5 明文）。</summary>
    [Fact]
    public async Task B_合法0小时LT_无日历也应只计时成功()
    {
        var result = await _solver.SolveAsync(Build(chainLtHours: 0m, withWorkWindow: false));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.DoesNotContain(result.UnscheduledTasks, u => u.DraftId == "D1");
        Assert.Empty(result.FinalTasks);
    }

    // ══════════════════════════════════════════════════════════
    // 二·补：**新契约 + 跨厂**（116 条的真实取源与真实厂关系）
    //   实测：Demand 厂 = BJ(2)/CN6课(4)/TJ(6)/SH(5)，起点 Stage = CN6_MACH/TJ_OUTS/SH_MACH，
    //   LT 40h 且 IsLeadTimeOnly=true，链只有一段；工序行在 TJ_MACH。
    //   载体核证（16_D1_B类116条载体核证.tsv）：116 条 LT/MSDC/厂级窗**全齐**。
    // ══════════════════════════════════════════════════════════

    /// <summary>
    /// **116 条真实形状（新契约 + Demand 厂≠Stage 执行厂）**：
    /// 单段链＝起点、LT 40h 且 LT-only、Stage 执行厂厂级窗在场、链外有 OP
    /// ⇒ 应只计时成功，不得整条未排。
    /// </summary>
    [Fact]
    public async Task B新契约_跨厂_LTonly_应只计时不计未排()
    {
        var result = await _solver.SolveAsync(Build(
            chainStage: "CN6_MACH", opStage: "TJ_MACH", chainLtHours: 40m,
            isLeadTimeOnly: true, useNewContract: true,
            demandFactory: 2, stageFactory: 4));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.DoesNotContain(result.UnscheduledTasks, u => u.DraftId == "D1");
        Assert.Empty(result.FinalTasks);
        AssertLegitTimingOnly(result, "CN6_MACH", 40m);
    }

    /// <summary>同上但 Demand 厂＝Stage 执行厂（实测 89 条 CN6课 即此）。</summary>
    [Fact]
    public async Task B新契约_同厂_LTonly_应只计时不计未排()
    {
        var result = await _solver.SolveAsync(Build(
            chainStage: "CN6_MACH", opStage: "TJ_MACH", chainLtHours: 40m,
            isLeadTimeOnly: true, useNewContract: true,
            demandFactory: 4, stageFactory: 4));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.DoesNotContain(result.UnscheduledTasks, u => u.DraftId == "D1");
        Assert.Empty(result.FinalTasks);
        AssertLegitTimingOnly(result, "CN6_MACH", 40m);
    }

    /// <summary>
    /// **新契约下缺厂级行** ⇒ 仍应未排（不得退用 Demand 厂或部门级窗凑）。
    /// </summary>
    [Fact]
    public async Task B新契约_跨厂_LTonly缺Stage厂厂级行_仍应未排()
    {
        var result = await _solver.SolveAsync(Build(
            chainStage: "CN6_MACH", opStage: "TJ_MACH", chainLtHours: 40m,
            isLeadTimeOnly: true, useNewContract: true, withFactoryWindow: false,
            demandFactory: 2, stageFactory: 4));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Contains(result.UnscheduledTasks, u => u.DraftId == "D1");
    }

    /// <summary>
    /// **三种实测起点 × 新契约**逐一起验（CN6_MACH 90 / TJ_OUTS 18 / SH_MACH 8）。
    /// </summary>
    [Theory]
    [InlineData("CN6_MACH", 4)]
    [InlineData("TJ_OUTS", 6)]
    [InlineData("SH_MACH", 5)]
    public async Task B新契约_三实测起点_均应只计时不计未排(string chainStage, int stageFactory)
    {
        var result = await _solver.SolveAsync(Build(
            chainStage: chainStage, opStage: "TJ_MACH", chainLtHours: 40m,
            isLeadTimeOnly: true, useNewContract: true,
            demandFactory: stageFactory, stageFactory: stageFactory));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.DoesNotContain(result.UnscheduledTasks, u => u.DraftId == "D1");
        Assert.DoesNotContain(result.FinalTasks, t => t.StageCode == "TJ_MACH");
        AssertLegitTimingOnly(result, chainStage, 40m);
    }

    /// <summary>
    /// **116 条最可能的真因（跨需求污染）**：同物料**另有需求 D2 从工序所在 Stage 起排**。
    /// `BuildRoutingGraphs` 是**物料级**的 ⇒ D2 把图建出来并共享 ⇒ D1 走「有图」正常路径
    /// ⇒ `GetOperationsFromStage(CN6_MACH)` 空 ⇒ `P2_NO_OPERATIONS` 整条未排，
    /// 而 D1 自己的权威链里 CN6_MACH 是**合法无 OP 段**，本应只计时成功。
    /// <para>本例把「邻需求建出的图不得污染本需求的纯 LT 判定」钉成反例。
    /// 若红：即坐实 116 条真因；若绿：说明该条件也不是真因，116 条仍属未闭合。</para>
    /// </summary>
    [Fact]
    public async Task B跨需求污染_邻需求从工序段起排_本需求仍应只计时()
    {
        var result = await _solver.SolveAsync(Build(
            chainStage: "CN6_MACH", opStage: "TJ_MACH", chainLtHours: 40m,
            isLeadTimeOnly: true, useNewContract: true,
            demandFactory: 4, stageFactory: 4, withSiblingAtOpStage: true));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.DoesNotContain(result.UnscheduledTasks, u => u.DraftId == "D1");
        AssertLegitTimingOnly(result, "CN6_MACH", 40m);
    }

    // ══════════════════════════════════════════════════════════
    // 三、回归保护：正常路径与条件③原始用途都不得被放宽
    // ══════════════════════════════════════════════════════════

    /// <summary>**回归保护**：链内起点本身有工序行时正常起排，行为不得被本命题改动。</summary>
    [Fact]
    public async Task 回归_链内起点有工序行_正常起排不受影响()
    {
        var result = await _solver.SolveAsync(Build(chainHasOps: true));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.DoesNotContain(result.UnscheduledTasks, u => u.DraftId == "D1");
        Assert.Contains(result.FinalTasks, t => t.StageCode == "CN6_MACH");
    }

    /// <summary>
    /// **回归保护（条件③原始用途）**：物料在**链内**有工序行却建不出图
    /// （部门上下文缺失导致 Phase1 剔光）⇒ 仍应未排，
    /// 不得借「无 Routing」放行掩盖 `BuildRoutingGraphs` 缺陷。
    /// </summary>
    [Fact]
    public async Task 回归_链内有工序行但被剔光_仍应未排不得掩盖()
    {
        var result = await _solver.SolveAsync(Build(chainHasOps: true, withChainMsdc: false));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Contains(result.UnscheduledTasks, u => u.DraftId == "D1");
    }

    /// <summary>
    /// **另两种实测起点**：TJ_OUTS 18 条 / SH_MACH 8 条，形状同上，逐一起验防只覆盖 CN6。
    /// </summary>
    [Theory]
    [InlineData("TJ_OUTS", "TJ_MACH")]
    [InlineData("SH_MACH", "TJ_MACH")]
    public async Task B其余起点_同样应只计时不计未排(string chainStage, string opStage)
    {
        var result = await _solver.SolveAsync(Build(chainStage: chainStage, opStage: opStage));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.DoesNotContain(result.UnscheduledTasks, u => u.DraftId == "D1");
        Assert.DoesNotContain(result.FinalTasks, t => t.StageCode == opStage);
        AssertLegitTimingOnly(result, chainStage, 8m);
    }
}
