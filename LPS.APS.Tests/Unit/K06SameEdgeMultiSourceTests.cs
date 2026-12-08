using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;
using RoutingOperation = LPS.APS.Core.Entities.APS.RoutingOperation;
using OperationResourceEligibility = LPS.APS.Core.Entities.APS.OperationResourceEligibility;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **0号位 v2.21 §4：同一父边的两笔合法来源（20+30）逐来源扣量**。
///
/// <para>此前回执的 20/30 是 **C1/C2 两条不同父边**；本文件补的是
/// **同一条 (P,C) 必要边**、同一个子需求 C 的两笔完成事件（时点不同）。</para>
///
/// <list type="bullet">
///   <item>P 落 50 ⇒ 同一边账 50、逐来源 20/30、两个余额 0；</item>
///   <item>P 开工不得早于**第二笔来源**合法到达；</item>
///   <item>负例：第二笔只有 19（总 49）⇒ 不得放行整批 50，局部未闭合。</item>
/// </list>
/// <para>纯内存、合成夹具，不连库。</para>
/// </summary>
public sealed class K06SameEdgeMultiSourceTests
{
    private static readonly DateTime D0 = new(2026, 12, 20, 8, 0, 0);
    private const int DeptId = 100;
    private const string Stage = "STAGE1";
    private const string OpCode = "OP10";
    private const int ChildMaterial = 971;
    private const int ParentMaterial = 972;
    private const int ChildResource = 1;
    private const int ParentResource = 2;

    [Fact]
    public void 同一边两来源20和30_父落50_逐来源20和30_不早于第二来源()
    {
        var request = Build(secondSourceQty: 30m);
        var constraints = new PhaseOneConstraintBuilder().BuildConstraints(request);

        var result = new PhaseTwoInitialScheduler().Schedule(request, constraints, CancellationToken.None);

        var pList = result.ScheduledTasks.Where(t => t.SourceDraftId == "P").ToList();
        Assert.True(pList.Count == 1,
            "P 未落：blocked=" + string.Join(" || ", constraints.Phase2BlockedDetails
                .Where(kv => kv.Key == "P").Select(kv => kv.Value))
            + "; notes=" + string.Join(" || ", constraints.TraceNotes
                .Where(n => n.Key == "P").Select(n => n.ReasonCode + "=" + n.Message)));
        var p = pList[0];
        Assert.Equal(50m, p.Quantity);

        // 同一边账：整 50 只记一次。
        Assert.Equal(50m, constraints.SharedSupplyCommittedByEdge[("P", "C")]);
        Assert.Equal(50m, constraints.SharedSupplyConsumedQty["C"]);

        // 逐来源：两笔真实来源分别扣 20/30，余额均为 0（不是按比例 25/25）。
        var bySource = constraints.SharedSupplyConsumedBySource
            .Where(kv => kv.Key.ChildKey == "C")
            .Select(kv => kv.Value)
            .OrderBy(v => v)
            .ToArray();
        Assert.Equal(new[] { 20m, 30m }, bySource);

        // 时间守恒：P 不得早于第二笔来源的合法到达时点（08:50）。
        var secondSourceAt = D0.AddMinutes(50);
        Assert.True(p.PlannedStartTime >= secondSourceAt,
            $"P 不得早于第二笔来源；P.Start={p.PlannedStartTime:O}，第二来源={secondSourceAt:O}");
    }

    [Fact]
    public void 同一边第二来源只有19_总49_不得放行整批50()
    {
        var request = Build(secondSourceQty: 19m);
        var constraints = new PhaseOneConstraintBuilder().BuildConstraints(request);

        var result = new PhaseTwoInitialScheduler().Schedule(request, constraints, CancellationToken.None);

        Assert.DoesNotContain(result.ScheduledTasks, t => t.SourceDraftId == "P");
        Assert.Contains(result.UnscheduledDemandKeys, k => k == "P");

        // 必须留「按业务顺序累计不足」证据，不能静默。
        Assert.True(
            constraints.TraceNotes.Any(n => n.Key == "P" && n.ReasonCode == "K06_SHARED_SUPPLY_UNREACHED")
            || constraints.Phase2BlockedDetails.TryGetValue("P", out var blocked)
               && blocked.Contains("P2_SHARED_SUPPLY_UNREACHED", StringComparison.Ordinal),
            "缺少 P 的共享供给不足证据：" + string.Join(" || ",
                constraints.TraceNotes.Where(n => n.Key == "P").Select(n => n.ReasonCode)));
        Assert.Equal(0m, constraints.SharedSupplyConsumedQty.GetValueOrDefault("C"));
    }

    private static DomainSolveRequest Build(decimal secondSourceQty)
        => new()
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = D0,
            PlanningEnd = D0.AddDays(30),
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                Demand("C", ChildMaterial, allocSeq: 1, qty: 20m + secondSourceQty, seq: 1),
                Demand("P", ParentMaterial, allocSeq: 2, qty: 50m, seq: 2)
            },
            MaterialRequirementLinks = new List<MaterialRequirementLink>
            {
                new()
                {
                    ConsumerLogicalDemandKey = "P", ProducerLogicalDemandKey = "C", ChildDemandKey = "C",
                    ConsumerMaterialId = ParentMaterial, ProducerMaterialId = ChildMaterial,
                    RequiredQty = 50m, ProducerAllocationSequence = 1L, LagMinutes = 0m
                }
            },
            // C 的两笔**合法来源**：同一子需求、同一父边，时点不同（20@08:30、30@08:50）。
            AllocationLineage = new List<AllocationLineage>
            {
                new()
                {
                    AllocationSequence = 1, DemandKey = "C", MaterialId = ChildMaterial,
                    SupplyType = "INVENTORY", SupplyKey = "S1", Quantity = 20m,
                    AvailableTime = D0.AddMinutes(30)
                },
                new()
                {
                    AllocationSequence = 2, DemandKey = "C", MaterialId = ChildMaterial,
                    SupplyType = "INVENTORY", SupplyKey = "S2", Quantity = secondSourceQty,
                    AvailableTime = D0.AddMinutes(50)
                }
            },
            // C 无 Routing、无 Task，但有一份合法 Stage LT（DEPT_EXACT）⇒ 父件可拿到可用时点。
            StageLeadTimes = new List<StageLeadTimeFact>
            {
                new() { MaterialId = ChildMaterial, StageCode = Stage, LeadTimeHours = 0.5m, MatchLevel = "DEPT_EXACT" }
            },
            StageSequenceChains = new List<StageSequenceChain>
            {
                new()
                {
                    MaterialId = ChildMaterial,
                    Stages = new List<StageSequenceStep>
                    {
                        new() { StageCode = Stage, StageSeq = 1, StageFactoryCode = "F0", StageFactoryId = 0 }
                    }
                }
            },
            RoutingOperations = new List<RoutingOperation>
            {
                Op(ParentMaterial)
            },
            OperationResourceEligibility = new List<OperationResourceEligibility>
            {
                Elig(ParentMaterial, ParentResource)
            },
            MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = ChildMaterial, StageCode = Stage, ProductionDepartmentId = DeptId },
                new() { MaterialId = ParentMaterial, StageCode = Stage, ProductionDepartmentId = DeptId }
            },
            DepartmentWorkWindows = new List<DepartmentWorkWindow>
            {
                new() { FactoryId = 0, DepartmentId = DeptId, Start = D0, End = D0.AddDays(30) }
            },
            Resources = new List<ResourceDefinition>
            {
                new() { ResourceId = ParentResource, ResourceCode = "RP", FactoryCode = "F1", Capacity = 1m }
            },
            // P 窗口覆盖第二笔来源之后即可。
            CalendarSlots = new List<ResourceCalendarSlot>
            {
                new() { ResourceId = ParentResource, Start = D0.AddMinutes(50), End = D0.AddHours(2), IsAvailable = true }
            },
            MaterialConstraints = new List<MaterialAvailabilitySlice>
            {
                new() { AllocationSequence = 1, MaterialId = ChildMaterial, FactoryId = 1, Quantity = 1000m, AvailableTime = D0 },
                new() { AllocationSequence = 2, MaterialId = ParentMaterial, FactoryId = 1, Quantity = 1000m, AvailableTime = D0 }
            },
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters
                {
                    SchedulingDirection = "FORWARD",
                    AllowMerge = false,
                    AllowSplit = true
                },
                BatchPolicies = new[]
                {
                    // C：按 Max=30 拆成 30+20（或 30+19）两笔真实完成来源。
                    new BatchPolicyRuleSnapshot
                    {
                        MaterialId = ChildMaterial, ProductionDepartmentId = DeptId,
                        MinExecutionBatchQty = null, MaxExecutionBatchQty = 30m,
                        AllowSplit = true, AllowMerge = false
                    },
                    // P：整批 50，不允许拆。
                    new BatchPolicyRuleSnapshot
                    {
                        MaterialId = ParentMaterial, ProductionDepartmentId = DeptId,
                        MinExecutionBatchQty = 50m, MaxExecutionBatchQty = 50m,
                        AllowSplit = false, AllowMerge = false
                    }
                }
            }
        };

    private static LogicalProductionDemand Demand(string key, int materialId, long allocSeq, decimal qty, int seq)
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
            RequiredAvailableTime = D0.AddDays(30),
            DemandSequence = seq,
            QuantityAuthority = QuantityAuthorityValues.None
        };

    private static RoutingOperation Op(int materialId) => new()
    {
        MaterialId = materialId, ProductionDepartmentId = DeptId, RouteCode = "DEFAULT", PathId = 1,
        OperationCode = OpCode, StageCode = Stage, StandardDuration = 60m, SetupTime = 0m
    };

    private static OperationResourceEligibility Elig(int materialId, int resourceId) => new()
    {
        MaterialId = materialId, ProductionDepartmentId = DeptId, RouteCode = "DEFAULT",
        OperationCode = OpCode, ResourceId = resourceId, Priority = 1, CapacityFactor = 1m
    };
}
