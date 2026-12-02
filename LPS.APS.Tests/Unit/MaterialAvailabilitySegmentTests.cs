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
/// **§3 第 6/8 组在 Solver 侧的「分段供给」判据**（0号位 v2.6 §3；Domain §11；
/// 04 V3.34 CF-W06 / Pegging v1.9 §12.4 / 09 v2.4 T-06）。
///
/// <para>冻结口径：跨域/跨厂供给必须保留 `Material + Quantity + AvailableTime` **分段**，
/// 不得压平成一段；下游只能在**累计可用量**达到真实必要量时点之后开工。</para>
///
/// <para>本测试覆盖 1号位 侧可判的部分（分段累计消费）；「SH 整单最后必要批 + LT 一次、
/// 目标侧唯一 AvailableTime」由 2号位 聚合，不属 Solver 职责（不重复断言）。</para>
///
/// <para>纯内存，`SolveAsync` 全链，不连库。</para>
/// </summary>
public class MaterialAvailabilitySegmentTests
{
    private static readonly DateTime PlanningStart = new DateTime(2026, 9, 1, 8, 0, 0);
    private static readonly DateTime PlanningEnd = new DateTime(2026, 9, 30);
    private static readonly DateTime T1 = new DateTime(2026, 9, 10, 8, 0, 0);
    private static readonly DateTime T2 = new DateTime(2026, 9, 15, 8, 0, 0);

    private readonly FiniteCapacitySolver _solver = new();

    [Fact]
    public async Task 需要60件_40加60两段_不得只看40就开工()
    {
        var result = await _solver.SolveAsync(Build(requiredQty: 60m));

        Assert.True(result.Success, result.ErrorMessage);
        var task = Assert.Single(result.FinalTasks);

        // 40@T1 不够 60 ⇒ 必须等 60@T2 到达（累计 100 ≥ 60）
        Assert.True(task.PlannedStartTime >= T2,
            $"需求 60 件，开工 {task.PlannedStartTime:O} 早于第二段 {T2:O}（把 40 当足了）");
    }

    [Fact]
    public async Task 需要40件_40加60两段_T1即可_不强迫等T2()
    {
        var result = await _solver.SolveAsync(Build(requiredQty: 40m));

        Assert.True(result.Success, result.ErrorMessage);
        var task = Assert.Single(result.FinalTasks);

        // 第一段 40 已足 ⇒ T1 即开工，不应被后续 60 拖延
        Assert.True(task.PlannedStartTime >= T1,
            $"开工 {task.PlannedStartTime:O} 早于第一段 {T1:O}");
        Assert.True(task.PlannedStartTime < T2,
            $"需求 40 件被 60 那段拖到 {task.PlannedStartTime:O}（强迫等 T2）");
    }

    [Fact]
    public async Task 单段100件_T2可用_需求60_T2开工()
    {
        // 对照：分段被压平为单段 100@T2 时，60 也只能 T2 开工
        var request = Build(requiredQty: 60m);
        request = new DomainSolveRequest
        {
            PlanVersionId = request.PlanVersionId,
            DomainKey = request.DomainKey,
            PlanningStart = request.PlanningStart,
            PlanningEnd = request.PlanningEnd,
            LogicalProductionDemands = request.LogicalProductionDemands,
            RoutingOperations = request.RoutingOperations,
            OperationResourceEligibility = request.OperationResourceEligibility,
            MaterialStageDepartmentContexts = request.MaterialStageDepartmentContexts,
            Resources = request.Resources,
            CalendarSlots = request.CalendarSlots,
            MaterialConstraints = new List<MaterialAvailabilitySlice>
            {
                new()
                {
                    AllocationSequence = 1,
                    MaterialId = 1,
                    FactoryId = 1,
                    Quantity = 100m,
                    AvailableTime = T2
                }
            },
            StrategySnapshot = request.StrategySnapshot
        };

        var result = await _solver.SolveAsync(request);

        Assert.True(result.Success, result.ErrorMessage);
        var task = Assert.Single(result.FinalTasks);
        Assert.True(task.PlannedStartTime >= T2);
    }

    private static DomainSolveRequest Build(decimal requiredQty)
    {
        const int deptId = 100;
        const string stage = "STAGE1";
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
            NetOutputQty = requiredQty,
            PlannedProcessQty = requiredQty,
            RequiredAvailableTime = new DateTime(2026, 9, 20),
            DemandSequence = 1
        };

        return new DomainSolveRequest
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = PlanningStart,
            PlanningEnd = PlanningEnd,
            LogicalProductionDemands = new List<LogicalProductionDemand> { demand },
            RoutingOperations = new List<RoutingOperation>
            {
                new()
                {
                    MaterialId = 1,
                    ProductionDepartmentId = deptId,
                    RouteCode = "DEFAULT",
                    PathId = 1,
                    OperationCode = opCode,
                    StageCode = stage,
                    StandardDuration = 60m * 60m,
                    SetupTime = 0m
                }
            },
            OperationResourceEligibility = new List<OperationResourceEligibility>
            {
                new()
                {
                    MaterialId = 1,
                    ProductionDepartmentId = deptId,
                    RouteCode = "DEFAULT",
                    OperationCode = opCode,
                    ResourceId = 1,
                    Priority = 1,
                    CapacityFactor = 1m
                }
            },
            MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = 1, StageCode = stage, ProductionDepartmentId = deptId }
            },
            Resources = new List<ResourceDefinition>
            {
                new() { ResourceId = 1, ResourceCode = "R1", FactoryCode = "F1", Capacity = 1m }
            },
            CalendarSlots = new List<ResourceCalendarSlot>
            {
                new() { ResourceId = 1, Start = PlanningStart, End = PlanningEnd, IsAvailable = true }
            },
            // ★ 两段：40 @ T1、60 @ T2（不压平成 100 @ T2）
            MaterialConstraints = new List<MaterialAvailabilitySlice>
            {
                new()
                {
                    AllocationSequence = 1,
                    MaterialId = 1,
                    FactoryId = 1,
                    Quantity = 40m,
                    AvailableTime = T1
                },
                new()
                {
                    AllocationSequence = 1,
                    MaterialId = 1,
                    FactoryId = 1,
                    Quantity = 60m,
                    AvailableTime = T2
                }
            },
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters { SchedulingDirection = "FORWARD" },
                BatchPolicies = TestBatchPolicy.Permissive(new[] { 1 }, deptId)
            }
        };
    }
}
