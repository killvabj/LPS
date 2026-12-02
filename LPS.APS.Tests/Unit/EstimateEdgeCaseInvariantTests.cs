using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using LPS.APS.Shared.Models;
using Xunit;
using RoutingOperation = LPS.APS.Core.Entities.APS.RoutingOperation;
using OperationResourceEligibility = LPS.APS.Core.Entities.APS.OperationResourceEligibility;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **I-08：估时计算层的零量/负量/缺有效工时不变式**（主账 v1.27 I-08）。
///
/// <para>逐字要求：「真实逐OP剩余量×有效秒求和后除60…当前计算层真实多Stage/多路径/**零量/负量/null/缺有效工时**测试；
/// 不得用估算替代承诺或下发」。</para>
///
/// <para>本文件不假设具体业务取舍，只钉**结构不变式**：任何输入都不得产出负时长任务、
/// 不得让完成时间早于开始时间、不得因零/负量而抛异常。具体「零量是否产任务」由既有批策略/门禁决定，
/// 这里只要求结果自洽。</para>
/// </summary>
public class EstimateEdgeCaseInvariantTests
{
    private static readonly DateTime D0 = new(2026, 9, 1, 8, 0, 0);
    private static readonly DateTime D1 = new(2026, 9, 30, 0, 0, 0);
    private const int DeptId = 100;

    // ── ① 零量需求 ⇒ 不崩、不产负时长 ──
    [Fact]
    public async Task 零量需求_不产负时长任务()
    {
        var result = await Solve(qty: 0m);

        AssertResultInvariants(result);
    }

    // ── ② 负量需求 ⇒ 不崩、不产负时长 ──
    [Fact]
    public async Task 负量需求_不产负时长任务()
    {
        var result = await Solve(qty: -5m);

        AssertResultInvariants(result);
    }

    // ── ③ 正常量 ⇒ 时长按 标准秒/件 × 量 ÷ 60 ──
    [Fact]
    public async Task 正常量_时长按秒换算分钟()
    {
        var result = await Solve(qty: 2m);

        Assert.True(result.Success, result.ErrorMessage);
        var task = Assert.Single(result.FinalTasks);
        // 1800 秒/件 = 30 分钟/件 × 2 件 = 60 分钟
        Assert.Equal(60m, task.EffectiveProcessMinutes);
        Assert.Equal(D0.AddMinutes(60), task.PlannedEndTime);
    }

    private static void AssertResultInvariants(DomainSolveResult result)
    {
        // 允许业务上判未排，但不得崩、不得给负时长
        foreach (var t in result.FinalTasks)
        {
            Assert.True(t.PlannedEndTime >= t.PlannedStartTime,
                $"任务 {t.FinalDraftId} 完成时间早于开始：{t.PlannedStartTime:O} → {t.PlannedEndTime:O}");
            if (t.EffectiveProcessMinutes is decimal eff)
            {
                Assert.True(eff >= 0m, $"任务 {t.FinalDraftId} 有效工时为负：{eff}");
            }
        }

        // 未排量不得为负（U 是真实缺口）
        foreach (var u in result.UnscheduledTasks)
        {
            Assert.True(u.UnscheduledQty >= -0.001m,
                $"需求 {u.DraftId} 未排量为负：{u.UnscheduledQty}");
        }
    }

    private static async Task<DomainSolveResult> Solve(decimal qty)
    {
        const string stage = "S1";
        const string opCode = "OP10";

        var demand = new LogicalProductionDemand
        {
            LogicalDemandKey = "d1",
            PlanVersionId = 1L,
            DomainKey = "DOMAIN",
            AllocationSequence = 1,
            DemandKey = "d1",
            MaterialId = 1,
            FactoryId = 1,
            StartStageCode = stage,
            NetOutputQty = qty,
            PlannedProcessQty = qty,
            RequiredAvailableTime = D1,
            DemandSequence = 1
        };

        var request = new DomainSolveRequest
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = D0,
            PlanningEnd = D1,
            LogicalProductionDemands = new List<LogicalProductionDemand> { demand },
            RoutingOperations = new List<RoutingOperation>
            {
                new()
                {
                    MaterialId = 1,
                    ProductionDepartmentId = DeptId,
                    RouteCode = "DEFAULT",
                    PathId = 1,
                    OperationCode = opCode,
                    StageCode = stage,
                    StandardDuration = 1800m,   // AE-003：1800 秒/件 = 30 分钟/件
                    SetupTime = 0m
                }
            },
            OperationResourceEligibility = new List<OperationResourceEligibility>
            {
                new()
                {
                    MaterialId = 1, ProductionDepartmentId = DeptId, RouteCode = "DEFAULT",
                    OperationCode = opCode, ResourceId = 1, Priority = 1, CapacityFactor = 1m
                }
            },
            MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = 1, StageCode = stage, ProductionDepartmentId = DeptId }
            },
            Resources = new List<ResourceDefinition>
            {
                new() { ResourceId = 1, ResourceCode = "R1", FactoryCode = "F1", Capacity = 1m }
            },
            CalendarSlots = new List<ResourceCalendarSlot>
            {
                new() { ResourceId = 1, Start = D0, End = D0.AddHours(48), IsAvailable = true }
            },
            MaterialConstraints = new List<MaterialAvailabilitySlice>
            {
                new() { AllocationSequence = 1, MaterialId = 1, FactoryId = 1, Quantity = 1000m, AvailableTime = D0 }
            },
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters { SchedulingDirection = "FORWARD" },
                BatchPolicies = TestBatchPolicy.Permissive(new[] { 1 }, DeptId)
            }
        };

        return await new FiniteCapacitySolver().SolveAsync(request);
    }
}
