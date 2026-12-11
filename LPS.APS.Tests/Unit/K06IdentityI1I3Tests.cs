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
/// **0号位 2026-12-10 v1.1 §5A/I1/I3**：
/// <list type="bullet">
///   <item><b>I1</b>：同一 MES 工单多个 Slice 必须同属一个 A/B、共享同一个 <c>ContinuationKey</c>；</item>
///   <item><b>I3</b>：C 桶一批展开多道工序，**Stage 自由量只扣一次/批**，不得按 Operation 累计。</item>
/// </list>
/// </summary>
public sealed class K06IdentityI1I3Tests
{
    private static readonly DateTime D0 = new(2026, 12, 21, 8, 0, 0);
    private const int DeptId = 941;
    private const string Stage = "CN_MACH";
    private const int MaterialId = 1003465;
    private const string Pi = "17288736";
    private const string ContKey = "CK-999725-17288736112043";

    // ─────────────────────────────────────────────────────────────────────
    //  I1：同一 WO 三片（不同起点工序）→ 同一个 ContinuationKey，不拆出第二个工单身份
    // ─────────────────────────────────────────────────────────────────────
    [Fact]
    public async Task I1_同一WO三片_共享同一ContinuationKey_不拆分()
    {
        var request = BuildI1();
        var result = await new FiniteCapacitySolver().SolveAsync(request);
        Assert.True(result.Success, result.ErrorMessage);

        var slices = new[] { "S1", "S2", "S3" };
        foreach (var s in slices)
        {
            var tasks = result.FinalTasks.Where(t => t.SourceDraftId == s).ToList();
            Assert.NotEmpty(tasks);
            // 每个 Slice 的 Task 必须原样保留同一个 ContinuationKey（1号位只消费、不解析 WO）。
            Assert.All(tasks, t => Assert.Equal(ContKey, t.ContinuationKey));
        }

        // 不存在第二个工单身份：所有 Slice 的 Key 集合只有一个值。
        var keys = result.FinalTasks.Select(t => t.ContinuationKey).Where(k => k is not null)
            .Distinct(StringComparer.Ordinal).ToList();
        Assert.Equal(new[] { ContKey }, keys);
    }

    // ─────────────────────────────────────────────────────────────────────
    //  I3：C 桶一批 250 展开 4 道工序 → Stage 自由量只扣 250 一次
    // ─────────────────────────────────────────────────────────────────────
    [Fact]
    public async Task I3_C桶一批四工序_Stage自由量只扣一次批净量()
    {
        var request = BuildI3();

        // Stage 累计账在 P2 出口（`InitialScheduleResult.PiStageCommitted`），
        // 走 P2 直接读，避免 P5 失败态清空结果。
        var constraints = new PhaseOneConstraintBuilder().BuildConstraints(request);
        var initial = new PhaseTwoInitialScheduler().Schedule(request, constraints, default);
        var snapshot = initial.PiStageCommitted;
        Assert.NotNull(snapshot);
        var committed = snapshot.Values.Sum();
        Assert.Equal(250m, committed);              // 只扣 250，不是 4×250=1000
        Assert.DoesNotContain(1000m, snapshot.Values);

        // 四道工序都有 Task，各 250。
        var tasks = initial.ScheduledTasks.Where(t => t.SourceDraftId == "C1").ToList();
        Assert.Equal(4, tasks.Count);
        Assert.All(tasks, t => Assert.Equal(250m, t.Quantity));
    }

    // ─────────────────────────────────────────────────────────────────────
    //  夹具
    // ─────────────────────────────────────────────────────────────────────
    private static DomainSolveRequest BuildI1() => Base(
        new List<LogicalProductionDemand>
        {
            Slice("S1", 250m, startOp: "J101", seq: 1),
            Slice("S2", 100m, startOp: "J102", seq: 2),
            Slice("S3", 50m, startOp: "J103", seq: 3)
        },
        stageFree: 1000m);

    private static DomainSolveRequest BuildI3() => Base(
        new List<LogicalProductionDemand> { Demand("C1", 250m, seq: 1, cont: false) },
        stageFree: 400m);

    private static LogicalProductionDemand Slice(string key, decimal qty, string startOp, int seq) => new()
    {
        LogicalDemandKey = key, DemandKey = "ORDER_" + key, AllocationSequence = seq,
        MaterialId = MaterialId, FactoryId = 2, IsRootDemand = true,
        StartStageCode = Stage, StartOperationCode = startOp,
        NetOutputQty = qty, PlannedProcessQty = qty, UOM = "PS", DemandSequence = seq,
        ProductionInstructionNo = Pi, IsContinuation = true,
        ContinuationKey = ContKey, RouteCode = "R1", PathId = 1, NoSplitMerge = true,
        RequiredAvailableTime = D0.AddDays(20), QuantityAuthority = QuantityAuthorityValues.None
    };

    private static LogicalProductionDemand Demand(string key, decimal qty, int seq, bool cont) => new()
    {
        LogicalDemandKey = key, DemandKey = "ORDER_" + key, AllocationSequence = seq,
        MaterialId = MaterialId, FactoryId = 2, IsRootDemand = true,
        StartStageCode = Stage, NetOutputQty = qty, PlannedProcessQty = qty, UOM = "PS",
        DemandSequence = seq, ProductionInstructionNo = Pi, IsContinuation = cont,
        RequiredAvailableTime = D0.AddDays(20), QuantityAuthority = QuantityAuthorityValues.None
    };

    private static DomainSolveRequest Base(List<LogicalProductionDemand> demands, decimal stageFree) => new()
    {
        PlanVersionId = 1, DomainKey = "DOMAIN",
        PlanningStart = D0, PlanningEnd = D0.AddDays(30),
        LogicalProductionDemands = demands,
        PiRemainingFacts = new List<PiRemainingFact>
        {
            new()
            {
                ProductionInstructionNo = Pi, MaterialId = MaterialId, FactoryId = 2,
                OrderType = "PRODUCTION_INSTRUCTION",
                PiQuantity = 2000m, PiReceivedQty = 0m, PiRemainingQty = 2000m
            }
        },
        PiStageQuantityBaselines = new List<PiStageQuantityBaseline>
        {
            new()
            {
                ProductionInstructionNo = Pi, MaterialId = MaterialId, StageCode = Stage,
                StageFreeEligibleQty = stageFree, AlreadyCommittedQty = 0m
            }
        },
        RoutingOperations = new List<RoutingOperation>
        {
            Op("J101"), Op("J102"), Op("J103"), Op("J104")
        },
        RoutingDependencies = new List<LPS.APS.Core.Entities.APS.RoutingDependency>
        {
            Dep("J101", "J102"), Dep("J102", "J103"), Dep("J103", "J104")
        },
        OperationResourceEligibility = new List<OperationResourceEligibility>
        {
            Elig("J101"), Elig("J102"), Elig("J103"), Elig("J104")
        },
        MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
        {
            new() { MaterialId = MaterialId, StageCode = Stage, ProductionDepartmentId = DeptId }
        },
        Resources = new List<ResourceDefinition>
        {
            new() { ResourceId = 9001, ResourceCode = "R1", FactoryCode = "CN", Capacity = 1m }
        },
        CalendarSlots = new List<ResourceCalendarSlot>
        {
            new() { ResourceId = 9001, Start = D0, End = D0.AddDays(30), IsAvailable = true }
        },
        MaterialConstraints = new List<MaterialAvailabilitySlice>
        {
            new() { AllocationSequence = 1, MaterialId = MaterialId, FactoryId = 2, Quantity = 5000m, AvailableTime = D0 }
        },
        StrategySnapshot = new SolverStrategySnapshot
        {
            Parameters = new FiniteCapacityParameters
            {
                SchedulingDirection = "FORWARD", AllowMerge = false, AllowSplit = false
            },
            BatchPolicies = new[]
            {
                new BatchPolicyRuleSnapshot
                {
                    MaterialId = MaterialId, ProductionDepartmentId = DeptId,
                    MinExecutionBatchQty = 1m, MaxExecutionBatchQty = 1000m,
                    AllowSplit = false, AllowMerge = false
                }
            }
        }
    };

    private static RoutingOperation Op(string op) => new()
    {
        MaterialId = MaterialId, ProductionDepartmentId = DeptId, RouteCode = "R1", PathId = 1,
        OperationCode = op, OperationName = op, StageCode = Stage, StandardDuration = 10m, SetupTime = 0m
    };

    private static LPS.APS.Core.Entities.APS.RoutingDependency Dep(string from, string to) => new()
    {
        MaterialId = MaterialId, ProductionDepartmentId = DeptId, RouteCode = "R1", PathId = 1,
        FromOperationCode = from, ToOperationCode = to, DependencyType = "ES", LagTime = 0m
    };

    private static OperationResourceEligibility Elig(string op) => new()
    {
        MaterialId = MaterialId, ProductionDepartmentId = DeptId, RouteCode = "R1",
        OperationCode = op, ResourceId = 9001, Priority = 1, CapacityFactor = 1m
    };
}
