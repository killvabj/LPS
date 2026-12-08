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
/// **Q11 闸门开启的 `SolveAsync` 负例**（0号位 v2.16 §3 共享供给逐父顺序消费）。
///
/// <para>场景：子件 C 只产 60（一批），两个父件 A、B 各要 40。按父件顺序消费：
/// A 先拿 40（T1 齐套），B 要累计 80 &gt; 60 ⇒ **台账必须判不可达**，不得把同一批 60
/// 同时算给两个父件、也不得静默当成已齐套。</para>
///
/// <para><b>现行口径（0号位 v2.19 §2.2/§2.3）</b>：按业务顺序累计必要量超过可证明供给 ⇒
/// **局部未闭合（fail-closed）**，不得回落「全量子件完工」把父件放行。故本用例断言：</para>
/// <list type="number">
///   <item>"C" 一批 60 落定，A 拿前 40（不早于 T1）；</item>
///   <item>B 需 40、剩余仅 20 ⇒ **B 不得整量排下**（不得因回落全量完工而出现在 FinalTasks）；</item>
///   <item>B 必须进未排，并带 `P2_SHARED_SUPPLY_UNREACHED` 出口证据（局部未闭合，不是业务无解）。</item>
/// </list>
/// <para>纯内存、合成夹具，不连库。</para>
/// </summary>
public sealed class SolveAsyncSharedSupplyNegativeTests
{
    private static readonly DateTime Day = new(2026, 9, 1, 0, 0, 0);
    private static readonly DateTime WindowStart = Day.AddHours(6);
    private static readonly DateTime WindowEnd = Day.AddHours(20);
    private const int DeptId = 100;
    private const int ChildMaterialId = 901;
    private const int ParentAMaterialId = 902;
    private const int ParentBMaterialId = 903;
    private const string Stage = "STAGE1";

    [Fact]
    public async Task 两父共享供给不足_第二父局部未闭合不排下()
    {
        var result = await new FiniteCapacitySolver().SolveAsync(Build());

        // 子件一批 60 必须落定（否则本用例什么都没验到）。
        var child = Assert.Single(result.FinalTasks.Where(t => t.MaterialId == ChildMaterialId));
        var t1 = child.PlannedEndTime;

        // A 拿前 40：有任务且不早于 T1。
        var a = Assert.Single(result.FinalTasks.Where(t => t.MaterialId == ParentAMaterialId));
        Assert.True(a.PlannedStartTime >= t1.AddMinutes(-1),
            $"A 早于子件齐套时点 {t1:O} 开工：{a.PlannedStartTime:O}");

        // B 需 40、剩余仅 20 ⇒ 不得整量排下（v2.19 §2.3 情形 1）。
        Assert.DoesNotContain(result.FinalTasks, t => t.MaterialId == ParentBMaterialId);
        var bUnscheduled = Assert.Single(result.UnscheduledTasks.Where(u => u.DraftId == "B"));
        Assert.Equal(40m, bUnscheduled.UnscheduledQty);

        // 必须带可定位的「共享供给不足 ⇒ 局部未闭合」证据，而不是静默通过。
        // P2 先记录一条，P4 再复核时也会留一条（K06_ 前缀）；两者任一即证明 fail-closed。
        Assert.Contains(result.SolveTraceNotes,
            n => n.Key == "B"
                 && (n.ReasonCode == "P2_SHARED_SUPPLY_UNREACHED"
                     || n.ReasonCode == "K06_SHARED_SUPPLY_UNREACHED"));
    }

    private static DomainSolveRequest Build()
    {
        var demands = new List<LogicalProductionDemand>
        {
            Demand("C", ChildMaterialId, 1L, 60m, 1, Day.AddHours(7).AddMinutes(30)),
            Demand("A", ParentAMaterialId, 2L, 40m, 2, Day.AddHours(6)),
            Demand("B", ParentBMaterialId, 3L, 40m, 3, Day.AddHours(6))
        };

        return new DomainSolveRequest
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = Day,
            PlanningEnd = Day.AddDays(30),
            LogicalProductionDemands = demands,
            MaterialRequirementLinks = new List<MaterialRequirementLink>
            {
                new()
                {
                    ConsumerLogicalDemandKey = "A",
                    ProducerLogicalDemandKey = "C",
                    ChildDemandKey = "C",
                    ConsumerMaterialId = ParentAMaterialId,
                    ProducerMaterialId = ChildMaterialId,
                    RequiredQty = 40m,
                    ProducerAllocationSequence = 1L,
                    LagMinutes = 0m
                },
                new()
                {
                    ConsumerLogicalDemandKey = "B",
                    ProducerLogicalDemandKey = "C",
                    ChildDemandKey = "C",
                    ConsumerMaterialId = ParentBMaterialId,
                    ProducerMaterialId = ChildMaterialId,
                    RequiredQty = 40m,
                    ProducerAllocationSequence = 1L,
                    LagMinutes = 0m
                }
            },
            RoutingOperations = new List<RoutingOperation>
            {
                Op(ChildMaterialId),
                Op(ParentAMaterialId),
                Op(ParentBMaterialId)
            },
            OperationResourceEligibility = new List<OperationResourceEligibility>
            {
                Elig(ChildMaterialId, 1),
                Elig(ParentAMaterialId, 2),
                Elig(ParentBMaterialId, 3)
            },
            MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = ChildMaterialId, StageCode = Stage, ProductionDepartmentId = DeptId },
                new() { MaterialId = ParentAMaterialId, StageCode = Stage, ProductionDepartmentId = DeptId },
                new() { MaterialId = ParentBMaterialId, StageCode = Stage, ProductionDepartmentId = DeptId }
            },
            Resources = new List<ResourceDefinition>
            {
                new() { ResourceId = 1, ResourceCode = "R1", FactoryCode = "F1", Capacity = 1m },
                new() { ResourceId = 2, ResourceCode = "R2", FactoryCode = "F1", Capacity = 1m },
                new() { ResourceId = 3, ResourceCode = "R3", FactoryCode = "F1", Capacity = 1m }
            },
            CalendarSlots = new List<ResourceCalendarSlot>
            {
                new() { ResourceId = 1, Start = WindowStart, End = WindowEnd, IsAvailable = true },
                new() { ResourceId = 2, Start = WindowStart, End = WindowEnd, IsAvailable = true },
                new() { ResourceId = 3, Start = WindowStart, End = WindowEnd, IsAvailable = true }
            },
            ExecutionConstraints = Array.Empty<ExecutionConstraint>(),
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters
                {
                    SchedulingDirection = "BACKWARD",
                    AllowMerge = false,
                    AllowSplit = false
                },
                BatchPolicies = new[]
                {
                    new BatchPolicyRuleSnapshot
                    {
                        MaterialId = ChildMaterialId, ProductionDepartmentId = DeptId,
                        MinExecutionBatchQty = 60m, MaxExecutionBatchQty = 60m,
                        AllowSplit = true, AllowMerge = false
                    },
                    TestBatchPolicy.Permissive(ParentAMaterialId, DeptId)[0],
                    TestBatchPolicy.Permissive(ParentBMaterialId, DeptId)[0]
                },
                SetupTransitionRules = Array.Empty<SetupTransitionRuleSnapshot>()
            }
        };
    }

    private static LogicalProductionDemand Demand(
        string key, int materialId, long allocSeq, decimal qty, int demandSeq, DateTime due)
        => new()
        {
            LogicalDemandKey = key,
            PlanVersionId = 1L,
            DomainKey = "DOMAIN",
            AllocationSequence = allocSeq,
            DemandKey = key,
            MaterialId = materialId,
            FactoryId = 1,
            StartStageCode = Stage,
            NetOutputQty = qty,
            PlannedProcessQty = qty,
            RequiredAvailableTime = due,
            DemandSequence = demandSeq,
            QuantityAuthority = QuantityAuthorityValues.None
        };

    private static RoutingOperation Op(int materialId) => new()
    {
        MaterialId = materialId,
        ProductionDepartmentId = DeptId,
        RouteCode = "DEFAULT",
        OperationCode = "OP10",
        StageCode = Stage,
        StandardDuration = 60m,    // 1 分钟/件
        OperationPlanningMode = "FINITE_RESOURCE"
    };

    private static OperationResourceEligibility Elig(int materialId, int resourceId) => new()
    {
        MaterialId = materialId,
        ProductionDepartmentId = DeptId,
        RouteCode = "DEFAULT",
        OperationCode = "OP10",
        ResourceId = resourceId,
        Priority = 1,
        CapacityFactor = 1m
    };
}
