using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **I-03 / FRZ-04**：Stage 的工作窗必须按**当前 Stage 的实际执行厂**取，
/// 不得继承上一 Stage 的厂、不得回落需求厂、厂不明不得假造时间。
///
/// <para>依据：0号位 v2.6 §2 I-03；r14511 §二；`StageTimingNodeBuilder.TryAdvanceByWorkHoursWithFactory`
/// 的取厂顺序 = ①链的 `StageFactoryId` → ②当前 Stage 部门的唯一所属厂 → ③未知即失败。</para>
///
/// <para>纯内存，`SolveAsync` 全链，不连库。</para>
/// </summary>
public class CrossFactoryWorkWindowTests
{
    private static readonly DateTime PlanningStart = new DateTime(2026, 9, 1);
    private static readonly DateTime PlanningEnd = new DateTime(2026, 10, 30);

    private readonly FiniteCapacitySolver _solver = new();

    [Fact]
    public async Task 需求厂1但Stage执行厂2_取厂2的WORK而非需求厂()
    {
        var request = Build(
            demandFactoryId: 1,
            stageFactoryId: 2,                 // 链给出**当前 Stage 的实际执行厂**
            departmentId: null,                // LT-only 段：不查部门
            leadHours: 10m,
            workFactoryId: 2);                 // 只有厂 2 有 WORK 窗；厂 1 没有

        var result = await _solver.SolveAsync(request);
        Assert.True(result.Success, result.ErrorMessage);

        var fact = Assert.Single(result.DemandCompletions, d => d.LogicalDemandKey == "d1");
        // 取了厂 2 的窗 ⇒ 有段时间（链上只 1 段）；若回落需求厂 1（无窗）⇒ 段为空
        Assert.Single(fact.StageTimings);
        Assert.True(fact.CompletionTime >= PlanningStart.AddHours(10),
            $"完成时间 {fact.CompletionTime:O} 应 >= 起点+10h（厂2 每日 9h WORK）");
        // 必须落在厂 2 的 WORK 内（08:00-17:00）
        Assert.True(fact.CompletionTime.Hour is >= 8 and <= 17,
            $"完成时间 {fact.CompletionTime:O} 落在厂 2 WORK 之外 ⇒ 可能套了别的厂日历");
    }

    [Fact]
    public async Task Stage执行厂不明_不继承上一Stage也不回落需求厂()
    {
        var request = Build(
            demandFactoryId: 1,
            stageFactoryId: null,              // 链未给厂
            departmentId: null,                // LT-only 无部门可反查厂
            leadHours: 10m,
            workFactoryId: 1);                 // 需求厂有窗也不能用

        var result = await _solver.SolveAsync(request);
        Assert.True(result.Success, result.ErrorMessage);

        var fact = Assert.Single(result.DemandCompletions, d => d.LogicalDemandKey == "d1");
        // 厂未知 ⇒ 不得假造时间：不产段时间
        Assert.Empty(fact.StageTimings);
    }

    private static DomainSolveRequest Build(
        int demandFactoryId,
        int? stageFactoryId,
        int? departmentId,
        decimal leadHours,
        int workFactoryId)
    {
        var workWindows = new List<DepartmentWorkWindow>();
        for (var d = 0; d < 45; d++)
        {
            var day = PlanningStart.AddDays(d);
            workWindows.Add(new DepartmentWorkWindow
            {
                FactoryId = workFactoryId,
                DepartmentId = null,          // 厂级行
                Start = day.AddHours(8),
                End = day.AddHours(17)
            });
        }

        return new DomainSolveRequest
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = PlanningStart,
            PlanningEnd = PlanningEnd,
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new()
                {
                    LogicalDemandKey = "d1",
                    PlanVersionId = 1L,
                    DomainKey = "DOMAIN",
                    AllocationSequence = 1,
                    DemandKey = "d1",
                    MaterialId = 1,
                    FactoryId = demandFactoryId,
                    StartStageCode = "S1",
                    NetOutputQty = 1m,
                    PlannedProcessQty = 1m,
                    RequiredAvailableTime = new DateTime(2026, 9, 20),
                    DemandSequence = 1
                }
            },
            StageSequenceChains = new List<StageSequenceChain>
            {
                new()
                {
                    MaterialId = 1,
                    Stages = new List<StageSequenceStep>
                    {
                        new()
                        {
                            StageCode = "S1",
                            StageSeq = 1,
                            ProductionDepartmentId = departmentId,
                            StageFactoryId = stageFactoryId
                        }
                    }
                }
            },
            StageLeadTimes = new List<StageLeadTimeFact>
            {
                new()
                {
                    MaterialId = 1,
                    StageCode = "S1",
                    LeadTimeHours = leadHours,
                    MatchLevel = "FACTORY_STAGE_DEFAULT",
                    IsLeadTimeOnly = true
                }
            },
            DepartmentWorkWindows = workWindows,
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters { SchedulingDirection = "FORWARD" },
                BatchPolicies = TestBatchPolicy.Permissive(new[] { 1 }, 100)
            }
        };
    }
}
