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
/// **适配器路径的后继 Setup 改写反例**（0号位 v2.14 §2 Q3 / R08 §二.3 的 adapter 侧补证）。
///
/// <para>场景：锁定后继 S（产品 3）在 09:00–10:00；P4 把 D1（产品 1）修到它前面 08:00–08:20。
/// 规则 `1→3 = 30min` ⇒ S 的前侧 Setup 必须被重算为 30min（占用起点前移到 08:30），
/// 且**不得与 D1 重叠**。同时验证 adapter 模式（`Forward`）与 Off 路径**逐值一致**。</para>
///
/// <para>纯内存、合成夹具，不连库。</para>
/// </summary>
public class K07AdapterSuccessorRewriteSolveAsyncTests
{
    private static readonly DateTime Day = new(2026, 12, 10, 0, 0, 0);
    private const int DeptId = 100;
    private const int MaterialD1 = 801;
    private const int MaterialLocked = 803;
    private const int ResourceId = 1;
    private const string Stage = "STAGE1";
    private const string OpCode = "OP10";

    [Fact]
    public async Task 插入到锁定后继之前_后继Setup被重算且不重叠()
    {
        var result = await new FiniteCapacitySolver { K07AdapterModeOverride = K07AdapterMode.Forward }
            .SolveAsync(Build());

        Assert.True(result.Success, result.ErrorMessage);

        var d1 = Assert.Single(result.FinalTasks.Where(t => t.MaterialId == MaterialD1));
        Assert.Equal(Day.AddHours(8), d1.PlannedStartTime);
        Assert.Equal(Day.AddHours(8).AddMinutes(20), d1.PlannedEndTime);

        var locked = Assert.Single(result.FinalTasks.Where(t => t.MaterialId == MaterialLocked));
        Assert.Equal(Day.AddHours(9), locked.PlannedStartTime);    // 加工起点不动（锁定）
        Assert.Equal(Day.AddHours(10), locked.PlannedEndTime);
        Assert.Equal(30m, locked.SetupTime);                        // 1→3 EXACT 规则

        // 不重叠：D1 结束 ≤ 后继占用起点（09:00 − 30min = 08:30）。
        Assert.True(d1.PlannedEndTime <= locked.PlannedStartTime.AddMinutes(-(double)locked.SetupTime),
            $"D1 结束 {d1.PlannedEndTime:O} 与后继占用起点重叠");
    }

    /// <summary>
    /// v2.19 §4：插入后**前置 Setup 只计一次**、后继 Setup 独立，两者都按真实邻居落值。
    /// X（产品 802，锁 06:00–07:00）→ D1（801，插到 08:00）→ S（803，锁 09:00–10:00）。
    /// 规则：802→801 = 10min、801→803 = 30min。
    /// </summary>
    [Fact]
    public async Task 前置Setup只计一次_后继Setup独立落值()
    {
        var result = await new FiniteCapacitySolver { K07AdapterModeOverride = K07AdapterMode.Forward }
            .SolveAsync(BuildWithPredecessor());

        Assert.True(result.Success, result.ErrorMessage);

        var d1 = Assert.Single(result.FinalTasks.Where(t => t.MaterialId == MaterialD1));
        var successor = Assert.Single(result.FinalTasks.Where(t => t.MaterialId == MaterialLocked));
        var predecessor = Assert.Single(result.FinalTasks.Where(t => t.MaterialId == 802));

        // 前置 X 不动。
        Assert.Equal(Day.AddHours(6), predecessor.PlannedStartTime);
        Assert.Equal(Day.AddHours(7), predecessor.PlannedEndTime);

        // D1：前置 Setup 只计 10（802→801），不是 10+30=40；起点在 X 之后。
        Assert.Equal(10m, d1.SetupTime);
        Assert.True(d1.PlannedStartTime >= Day.AddHours(7),
            $"D1 起点 {d1.PlannedStartTime:O} 早于前置 X 结束");

        // 后继 S：后侧 Setup 独立 30（801→803），加工起点不动。
        Assert.Equal(Day.AddHours(9), successor.PlannedStartTime);
        Assert.Equal(30m, successor.SetupTime);

        // 无重叠：D1 结束 ≤ S 占用起点；D1 占用起点 ≥ X 结束。
        Assert.True(d1.PlannedEndTime <= successor.PlannedStartTime.AddMinutes(-(double)successor.SetupTime));
        Assert.True(d1.PlannedStartTime.AddMinutes(-(double)d1.SetupTime) >= predecessor.PlannedEndTime);
    }

    [Fact]
    public async Task 同一夹具_适配器与关闭逐值一致()
    {
        var baseline = await new FiniteCapacitySolver { K07AdapterModeOverride = K07AdapterMode.Off }
            .SolveAsync(Build());
        var adapted = await new FiniteCapacitySolver { K07AdapterModeOverride = K07AdapterMode.Forward }
            .SolveAsync(Build());

        Assert.True(baseline.Success, baseline.ErrorMessage);
        Assert.True(adapted.Success, adapted.ErrorMessage);

        static string[] Keys(DomainSolveResult r) => r.FinalTasks
            .Select(t => $"{t.MaterialId}|{t.ResourceId}|{t.PlannedStartTime:O}|{t.PlannedEndTime:O}|{t.SetupTime}")
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(Keys(baseline), Keys(adapted));
    }

    private static DomainSolveRequest Build()
        => new()
        {
            PlanVersionId = 1,
            ScheduleRunId = 42,
            DomainKey = "DOMAIN",
            PlanningStart = Day,
            PlanningEnd = Day.AddDays(30),
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                // D1：倒排交期 08:00 ⇒ 候选起点 07:40 < 日历起点 ⇒ Phase2 失败，由 Phase4 正排修复。
                new()
                {
                    LogicalDemandKey = "D1",
                    AllocationSequence = 1,
                    DemandKey = "D1",
                    MaterialId = MaterialD1,
                    FactoryId = 1,
                    StartStageCode = Stage,
                    StartOperationCode = OpCode,
                    NetOutputQty = 20m,
                    PlannedProcessQty = 20m,
                    RequiredAvailableTime = Day.AddHours(8),
                    DemandSequence = 1,
                    QuantityAuthority = QuantityAuthorityValues.None
                },
                // 锁定后继：60 件全部锁定在 09:00–10:00（无剩余份额）。
                new()
                {
                    LogicalDemandKey = "D2",
                    AllocationSequence = 2,
                    DemandKey = "D2",
                    MaterialId = MaterialLocked,
                    FactoryId = 1,
                    StartStageCode = Stage,
                    StartOperationCode = OpCode,
                    NetOutputQty = 60m,
                    PlannedProcessQty = 60m,
                    RequiredAvailableTime = Day.AddHours(20),
                    DemandSequence = 2,
                    QuantityAuthority = QuantityAuthorityValues.None
                }
            },
            RoutingOperations = new List<RoutingOperation>
            {
                Op(MaterialD1),
                Op(MaterialLocked)
            },
            OperationResourceEligibility = new List<OperationResourceEligibility>
            {
                Elig(MaterialD1),
                Elig(MaterialLocked)
            },
            MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = MaterialD1, StageCode = Stage, ProductionDepartmentId = DeptId },
                new() { MaterialId = MaterialLocked, StageCode = Stage, ProductionDepartmentId = DeptId }
            },
            Resources = new List<ResourceDefinition>
            {
                new() { ResourceId = ResourceId, ResourceCode = "R1", FactoryCode = "F1", Capacity = 1m }
            },
            CalendarSlots = new List<ResourceCalendarSlot>
            {
                new() { ResourceId = ResourceId, Start = Day.AddHours(8), End = Day.AddHours(18), IsAvailable = true }
            },
            ExecutionConstraints = new List<ExecutionConstraint>
            {
                new()
                {
                    DraftId = "D2",
                    ResourceId = ResourceId,
                    LockedStart = Day.AddHours(9),
                    LockedEnd = Day.AddHours(10),
                    ConstraintType = "DISPATCHED_IMMOVABLE",
                    StageCode = Stage,
                    OperationCode = OpCode,
                    LockedQuantity = 60m,
                    LockedNetOutputQty = 60m,
                    LockedPlannedProcessQty = 60m
                }
            },
            MaterialConstraints = new List<MaterialAvailabilitySlice>
            {
                new() { AllocationSequence = 1, MaterialId = MaterialD1, FactoryId = 1, Quantity = 1000m, AvailableTime = Day },
                new() { AllocationSequence = 2, MaterialId = MaterialLocked, FactoryId = 1, Quantity = 1000m, AvailableTime = Day }
            },
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters
                {
                    SchedulingDirection = "BACKWARD",
                    AllowMerge = false,
                    AllowSplit = false
                },
                BatchPolicies = TestBatchPolicy.Permissive(new[] { MaterialD1, MaterialLocked }, DeptId),
                SetupTransitionRules = new List<SetupTransitionRuleSnapshot>
                {
                    new()
                    {
                        ProductionDepartmentId = DeptId,
                        StageCode = Stage,
                        OperationCode = OpCode,
                        ResourceId = ResourceId,
                        FromMaterialId = MaterialD1,
                        ToMaterialId = MaterialLocked,
                        RuleType = "EXACT",
                        SetupMinutes = 30m
                    }
                }
            }
        };

    private static DomainSolveRequest BuildWithPredecessor()
        => new()
        {
            PlanVersionId = 1,
            ScheduleRunId = 42,
            DomainKey = "DOMAIN",
            PlanningStart = Day,
            PlanningEnd = Day.AddDays(30),
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new()
                {
                    LogicalDemandKey = "X", AllocationSequence = 1, DemandKey = "X",
                    MaterialId = 802, FactoryId = 1, StartStageCode = Stage, StartOperationCode = OpCode,
                    NetOutputQty = 60m, PlannedProcessQty = 60m, RequiredAvailableTime = Day.AddHours(20),
                    DemandSequence = 1, QuantityAuthority = QuantityAuthorityValues.None
                },
                new()
                {
                    LogicalDemandKey = "D1", AllocationSequence = 2, DemandKey = "D1",
                    MaterialId = MaterialD1, FactoryId = 1, StartStageCode = Stage, StartOperationCode = OpCode,
                    NetOutputQty = 20m, PlannedProcessQty = 20m, RequiredAvailableTime = Day.AddHours(8),
                    DemandSequence = 2, QuantityAuthority = QuantityAuthorityValues.None
                },
                new()
                {
                    LogicalDemandKey = "S", AllocationSequence = 3, DemandKey = "S",
                    MaterialId = MaterialLocked, FactoryId = 1, StartStageCode = Stage, StartOperationCode = OpCode,
                    NetOutputQty = 60m, PlannedProcessQty = 60m, RequiredAvailableTime = Day.AddHours(20),
                    DemandSequence = 3, QuantityAuthority = QuantityAuthorityValues.None
                }
            },
            RoutingOperations = new List<RoutingOperation> { Op(802), Op(MaterialD1), Op(MaterialLocked) },
            OperationResourceEligibility = new List<OperationResourceEligibility>
            {
                Elig(802), Elig(MaterialD1), Elig(MaterialLocked)
            },
            MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = 802, StageCode = Stage, ProductionDepartmentId = DeptId },
                new() { MaterialId = MaterialD1, StageCode = Stage, ProductionDepartmentId = DeptId },
                new() { MaterialId = MaterialLocked, StageCode = Stage, ProductionDepartmentId = DeptId }
            },
            Resources = new List<ResourceDefinition>
            {
                new() { ResourceId = ResourceId, ResourceCode = "R1", FactoryCode = "F1", Capacity = 1m }
            },
            // 与既有用例同口径：日历从 08:00 起，D1 倒排候选 07:40 越界 ⇒ P4 正排修复到 08:00。
            CalendarSlots = new List<ResourceCalendarSlot>
            {
                new() { ResourceId = ResourceId, Start = Day.AddHours(8), End = Day.AddHours(18), IsAvailable = true }
            },
            ExecutionConstraints = new List<ExecutionConstraint>
            {
                new()
                {
                    DraftId = "X", ResourceId = ResourceId,
                    LockedStart = Day.AddHours(6), LockedEnd = Day.AddHours(7),
                    ConstraintType = "DISPATCHED_IMMOVABLE",
                    StageCode = Stage, OperationCode = OpCode,
                    LockedQuantity = 60m, LockedNetOutputQty = 60m, LockedPlannedProcessQty = 60m
                },
                new()
                {
                    DraftId = "S", ResourceId = ResourceId,
                    LockedStart = Day.AddHours(9), LockedEnd = Day.AddHours(10),
                    ConstraintType = "DISPATCHED_IMMOVABLE",
                    StageCode = Stage, OperationCode = OpCode,
                    LockedQuantity = 60m, LockedNetOutputQty = 60m, LockedPlannedProcessQty = 60m
                }
            },
            MaterialConstraints = new List<MaterialAvailabilitySlice>
            {
                new() { AllocationSequence = 1, MaterialId = 802, FactoryId = 1, Quantity = 1000m, AvailableTime = Day },
                new() { AllocationSequence = 2, MaterialId = MaterialD1, FactoryId = 1, Quantity = 1000m, AvailableTime = Day },
                new() { AllocationSequence = 3, MaterialId = MaterialLocked, FactoryId = 1, Quantity = 1000m, AvailableTime = Day }
            },
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters
                {
                    SchedulingDirection = "BACKWARD",
                    AllowMerge = false,
                    AllowSplit = false
                },
                BatchPolicies = TestBatchPolicy.Permissive(new[] { 802, MaterialD1, MaterialLocked }, DeptId),
                SetupTransitionRules = new List<SetupTransitionRuleSnapshot>
                {
                    new()
                    {
                        ProductionDepartmentId = DeptId, StageCode = Stage, OperationCode = OpCode,
                        ResourceId = ResourceId, FromMaterialId = 802, ToMaterialId = MaterialD1,
                        RuleType = "EXACT", SetupMinutes = 10m
                    },
                    new()
                    {
                        ProductionDepartmentId = DeptId, StageCode = Stage, OperationCode = OpCode,
                        ResourceId = ResourceId, FromMaterialId = MaterialD1, ToMaterialId = MaterialLocked,
                        RuleType = "EXACT", SetupMinutes = 30m
                    }
                }
            }
        };

    private static RoutingOperation Op(int materialId) => new()
    {
        MaterialId = materialId,
        ProductionDepartmentId = DeptId,
        RouteCode = "DEFAULT",
        PathId = 1,
        OperationCode = OpCode,
        StageCode = Stage,
        StandardDuration = 60m,    // 1 分钟/件
        SetupTime = 0m
    };

    private static OperationResourceEligibility Elig(int materialId) => new()
    {
        MaterialId = materialId,
        ProductionDepartmentId = DeptId,
        RouteCode = "DEFAULT",
        OperationCode = OpCode,
        ResourceId = ResourceId,
        Priority = 1,
        CapacityFactor = 1m
    };
}
