using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;
using RoutingOperation = LPS.APS.Core.Entities.APS.RoutingOperation;
using OperationResourceEligibility = LPS.APS.Core.Entities.APS.OperationResourceEligibility;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// §3 第 7 组「LT-only」：子件**无 Routing**、只有合法 Stage 链与小时 LT 时，
/// 其**真实 WORK/LT 累计时间**必须纳入父件下界，且**不冒充 Operation Task**。
///
/// <para>依据：0号位 v2.6 §3「子件必要无Routing阶段的实际WORK/LT纳入父件下界，不冒充Operation Task」；
/// O-009（2026-11-23 §二A）；`PhaseTwoInitialScheduler.BuildLeadTimeOnlyCompletion`（默认启用）。</para>
///
/// <para>纯内存，`FiniteCapacitySolver.SolveAsync` 全链，不连库。</para>
/// </summary>
public class CrossMaterialLeadTimeOnlyTests
{
    private static readonly DateTime PlanningStart = new DateTime(2026, 9, 1);
    private static readonly DateTime PlanningEnd = new DateTime(2026, 10, 30);

    private readonly FiniteCapacitySolver _solver = new();

    [Fact]
    public async Task 无Routing子件_其LT累计时间纳入父件下界_且不产Task()
    {
        const int deptId = 100;
        const string childStage1 = "S1_MACH";
        const string childStage2 = "S2_FINAL";
        const string parentStage = "P_ASSY";
        const string opCode = "OP10";

        var demands = new List<LogicalProductionDemand>
        {
            // 子件：无任何 Routing 行，仅 Stage 链 + LT
            new()
            {
                LogicalDemandKey = "child",
                PlanVersionId = 1L,
                DomainKey = "DOMAIN",
                AllocationSequence = 1,
                DemandKey = "child",
                MaterialId = 1,
                FactoryId = 1,
                StartStageCode = childStage1,
                NetOutputQty = 1m,
                PlannedProcessQty = 1m,
                RequiredAvailableTime = new DateTime(2026, 9, 20),
                DemandSequence = 1
            },
            // 父件：正常 Routing
            new()
            {
                LogicalDemandKey = "parent",
                PlanVersionId = 1L,
                DomainKey = "DOMAIN",
                AllocationSequence = 2,
                DemandKey = "parent",
                MaterialId = 2,
                FactoryId = 1,
                StartStageCode = parentStage,
                NetOutputQty = 1m,
                PlannedProcessQty = 1m,
                RequiredAvailableTime = new DateTime(2026, 9, 30),
                DemandSequence = 2
            }
        };

        // 子件 Stage 链（每段都带权威执行厂，LT-only 段不查部门）
        var chains = new List<StageSequenceChain>
        {
            new()
            {
                MaterialId = 1,
                Stages = new List<StageSequenceStep>
                {
                    new() { StageCode = childStage1, StageSeq = 1, ProductionDepartmentId = deptId, StageFactoryId = 1 },
                    new() { StageCode = childStage2, StageSeq = 2, ProductionDepartmentId = null, StageFactoryId = 1 }
                }
            }
        };

        var leadTimes = new List<StageLeadTimeFact>
        {
            // S1：40 小时，需部门与部门级工作窗
            new() { MaterialId = 1, StageCode = childStage1, LeadTimeHours = 40m, MatchLevel = "DEPT_EXACT", IsLeadTimeOnly = false },
            // S2：0 小时（合法命中值），LT-only 段
            new() { MaterialId = 1, StageCode = childStage2, LeadTimeHours = 0m, MatchLevel = "FACTORY_STAGE_DEFAULT", IsLeadTimeOnly = true }
        };

        var deptContexts = new List<MaterialStageDepartmentContextDto>
        {
            new() { MaterialId = 1, StageCode = childStage1, ProductionDepartmentId = deptId },
            new() { MaterialId = 2, StageCode = parentStage, ProductionDepartmentId = deptId }
        };

        // 每日 08:00-17:00：一条部门级（子件 S1）+ 一条厂级（子件 S2 用）
        var workWindows = new List<DepartmentWorkWindow>();
        for (var d = 0; d < 45; d++)
        {
            var day = PlanningStart.AddDays(d);
            workWindows.Add(new DepartmentWorkWindow
            {
                FactoryId = 1,
                DepartmentId = deptId,
                Start = day.AddHours(8),
                End = day.AddHours(17)
            });
            workWindows.Add(new DepartmentWorkWindow
            {
                FactoryId = 1,
                DepartmentId = null,
                Start = day.AddHours(8),
                End = day.AddHours(17)
            });
        }

        var routingOps = new List<RoutingOperation>
        {
            new()
            {
                MaterialId = 2,
                ProductionDepartmentId = deptId,
                RouteCode = "DEFAULT",
                OperationCode = opCode,
                StageCode = parentStage,
                StandardDuration = 60m * 60m,
                SetupTime = 0m
            }
        };

        var eligibilities = new List<OperationResourceEligibility>
        {
            new()
            {
                MaterialId = 2,
                ProductionDepartmentId = deptId,
                RouteCode = "DEFAULT",
                OperationCode = opCode,
                ResourceId = 2,
                Priority = 1,
                CapacityFactor = 1m
            }
        };

        var resources = new List<ResourceDefinition>
        {
            new() { ResourceId = 2, ResourceCode = "R2", FactoryCode = "F1", Capacity = 1m }
        };

        var calendarSlots = new List<ResourceCalendarSlot>
        {
            new() { ResourceId = 2, Start = PlanningStart, End = PlanningEnd, IsAvailable = true }
        };

        var links = new List<MaterialRequirementLink>
        {
            new()
            {
                ConsumerLogicalDemandKey = "parent",
                ProducerLogicalDemandKey = "child",
                ConsumerMaterialId = 2,
                ProducerMaterialId = 1,
                RequiredQty = 1m,
                ProducerAllocationSequence = 1
            }
        };

        var request = new DomainSolveRequest
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = PlanningStart,
            PlanningEnd = PlanningEnd,
            LogicalProductionDemands = demands,
            MaterialRequirementLinks = links,
            RoutingOperations = routingOps,
            OperationResourceEligibility = eligibilities,
            MaterialStageDepartmentContexts = deptContexts,
            Resources = resources,
            CalendarSlots = calendarSlots,
            StageSequenceChains = chains,
            StageLeadTimes = leadTimes,
            DepartmentWorkWindows = workWindows,
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters { SchedulingDirection = "FORWARD" },
                BatchPolicies = TestBatchPolicy.Permissive(new[] { 1, 2 }, deptId)
            }
        };

        var result = await _solver.SolveAsync(request);

        Assert.True(result.Success, result.ErrorMessage);

        // ① 子件**不产 Task**（不冒充 Operation Task）
        Assert.DoesNotContain(result.FinalTasks, t => t.SourceDraftId == "child");

        // ② 子件必须产出**纯 LT 时间段**（时间有真实依据）
        //   ⚠ `CompletionTimeCertain` 不在此断言：0号位 第七轮 §八.3 既定口径是
        //     「无末端 Task ⇒ 路径未唯一确定 ⇒ false（不得当权威承诺）」，但 `false` **不阻碍**
        //     它作为父件下界（`BuildLeadTimeOnlyCompletion` 只认「无末端 Task + 有段」）。
        //     v2.6 §3 第7组要求的是**纳入父件下界**，不是把 `false` 改 `true`。
        var childCompletion = Assert.Single(result.DemandCompletions, d => d.LogicalDemandKey == "child");
        Assert.Equal(2, childCompletion.StageTimings.Count);
        // 40 小时 ÷ 每日 9 小时 ⇒ 至少跨到 9-05，远晚于 PlanningStart
        Assert.True(childCompletion.CompletionTime >= PlanningStart.AddHours(40),
            $"子件 LT 完成时间 {childCompletion.CompletionTime:O} 应 >= 起点+40h（WORK 不足时只会更晚）");

        // ③ 父件下界必须纳入该时间：父件开工 >= 子件 LT 完成时间
        var parentTask = Assert.Single(result.FinalTasks, t => t.SourceDraftId == "parent");
        Assert.True(parentTask.PlannedStartTime >= childCompletion.CompletionTime,
            $"父件开工 {parentTask.PlannedStartTime:O} 应 >= 子件 LT 完成 {childCompletion.CompletionTime:O}");
    }
}
