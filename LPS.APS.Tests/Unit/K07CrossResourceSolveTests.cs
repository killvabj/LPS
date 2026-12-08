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
/// **K07 跨资源选择的入口级正反例**（0号位 v2.17 §1「跨资源选择…关键正反例」；
/// 四层次序取 G3 裁决「按期最优先」，不得以单槽最早代替完整合法候选比较）。
///
/// <list type="number">
///   <item><b>正例</b>：两台资源都按期 ⇒ 按 Priority 层选高偏好那台（**哪怕它开工更晚**），
///     证明不是「谁槽最早选谁」；</item>
///   <item><b>反例</b>：高偏好那台**不按期**、低偏好那台按期 ⇒ 必须选低偏好按期那台，
///     证明 Priority 是软偏好、按期优先。</item>
/// </list>
///
/// <para>两侧均在 `K07AdapterMode.Both` 下执行（受控启用路径），Off 逐字不变由既有用例覆盖。
/// 纯内存、合成夹具，不连库。</para>
/// </summary>
public class K07CrossResourceSolveTests
{
    private static readonly DateTime D0 = new(2026, 12, 18, 8, 0, 0);
    private static readonly DateTime D1 = new(2026, 12, 30, 0, 0, 0);
    private const int DeptId = 100;
    private const int HighPrefResource = 1;   // Priority 1
    private const int LowPrefResource = 2;    // Priority 2
    private const string Stage = "STAGE1";
    private const string OpCode = "OP10";

    [Fact]
    public async Task 正例_两台都按期_按Priority选高偏好_而非最早槽()
    {
        // 高偏好 R1 只有 10:00 起有空；低偏好 R2 08:00 就有空。交期 20:00 ⇒ 两台都按期。
        var result = await new FiniteCapacitySolver { K07AdapterModeOverride = K07AdapterMode.Both }
            .SolveAsync(Build(due: D0.AddHours(12)));

        Assert.True(result.Success, result.ErrorMessage);
        var task = Assert.Single(result.FinalTasks);
        Assert.Equal(HighPrefResource, task.ResourceId);
        Assert.True(task.PlannedStartTime >= D0.AddHours(2),
            $"选中了高偏好但早于其可用起点：{task.PlannedStartTime:O}");
    }

    [Fact]
    public async Task 反例_高偏好不按期_必须选低偏好按期()
    {
        // 交期 09:30：R1（10:00 起）**不按期**；R2（08:00 起）按期 ⇒ 必须选 R2。
        var result = await new FiniteCapacitySolver { K07AdapterModeOverride = K07AdapterMode.Both }
            .SolveAsync(Build(due: D0.AddHours(1.5)));

        Assert.True(result.Success, result.ErrorMessage);
        var task = Assert.Single(result.FinalTasks);
        Assert.Equal(LowPrefResource, task.ResourceId);
        Assert.True(task.PlannedEndTime <= D0.AddHours(1.5),
            $"选中方案未按期：{task.PlannedEndTime:O}");
    }

    /// <summary>
    /// R1：10:00–12:00 有窗（Priority 1）；R2：08:00–12:00 有窗（Priority 2）；需求 60 分钟。
    /// </summary>
    private static DomainSolveRequest Build(DateTime due)
        => new()
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = D0,
            PlanningEnd = D1,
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
                    FactoryId = 1,
                    StartStageCode = Stage,
                    NetOutputQty = 1m,
                    PlannedProcessQty = 1m,
                    RequiredAvailableTime = due,
                    DemandSequence = 1
                }
            },
            RoutingOperations = new List<RoutingOperation>
            {
                new()
                {
                    MaterialId = 1, ProductionDepartmentId = DeptId, RouteCode = "DEFAULT", PathId = 1,
                    OperationCode = OpCode, StageCode = Stage, StandardDuration = 3600m, SetupTime = 0m
                }
            },
            OperationResourceEligibility = new List<OperationResourceEligibility>
            {
                new()
                {
                    MaterialId = 1, ProductionDepartmentId = DeptId, RouteCode = "DEFAULT",
                    OperationCode = OpCode, ResourceId = HighPrefResource, Priority = 1, CapacityFactor = 1m
                },
                new()
                {
                    MaterialId = 1, ProductionDepartmentId = DeptId, RouteCode = "DEFAULT",
                    OperationCode = OpCode, ResourceId = LowPrefResource, Priority = 2, CapacityFactor = 1m
                }
            },
            MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = 1, StageCode = Stage, ProductionDepartmentId = DeptId }
            },
            Resources = new List<ResourceDefinition>
            {
                new() { ResourceId = HighPrefResource, ResourceCode = "R1", FactoryCode = "F1", Capacity = 1m },
                new() { ResourceId = LowPrefResource, ResourceCode = "R2", FactoryCode = "F1", Capacity = 1m }
            },
            CalendarSlots = new List<ResourceCalendarSlot>
            {
                new() { ResourceId = HighPrefResource, Start = D0.AddHours(2), End = D0.AddHours(4), IsAvailable = true },
                new() { ResourceId = LowPrefResource, Start = D0, End = D0.AddHours(4), IsAvailable = true }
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
}
