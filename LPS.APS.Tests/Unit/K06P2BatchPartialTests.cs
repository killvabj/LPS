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
/// **0号位 v2.21 §3.1-3：P2 共享供给按「批」判断，不再按整需求一刀切**。
///
/// <para>父件 P 净量 40、批策略 20/20（可拆）；子件 C 只产 20。旧口径在批形成之前
/// 按整需求 40 判「供给不足」⇒ 整个需求不产计划（连合法的 20 批也丢掉）。
/// 新口径：需求级只记推迟，批循环内逐批判断 ⇒ **第一批 20 落定、第二批 20 失败**，
/// U=20、逐边提交 20。时间上第一批仍不得早于 C 批完工。</para>
/// <para>纯内存、合成夹具，不连库。</para>
/// </summary>
public sealed class K06P2BatchPartialTests
{
    private static readonly DateTime D0 = new(2026, 12, 23, 8, 0, 0);
    private const int DeptId = 100;
    private const string Stage = "STAGE1";
    private const string OpCode = "OP10";
    private const int ChildMaterial = 991;
    private const int ParentMaterial = 992;
    private const int ChildResource = 1;
    private const int ParentResource = 2;

    [Fact]
    public void 供给只有20_父可拆40成20加20_只落第一批20_U20()
    {
        var request = Build();
        var constraints = new PhaseOneConstraintBuilder().BuildConstraints(request);

        var result = new PhaseTwoInitialScheduler().Schedule(request, constraints, CancellationToken.None);

        // 批方案 = 多批（可拆；具体切分由经济软层择优，只要求 ≥2 批）。
        var plans = constraints.ExecutionBatchPlans["P"];
        Assert.True(plans.Count > 1, "P 应拆成多批，实际 " + plans.Count + " 批");

        var pTasks = result.ScheduledTasks.Where(t => t.SourceDraftId == "P").ToList();
        Assert.True(pTasks.Count == 1,
            "P 任务数=" + pTasks.Count
            + "；unsched=" + string.Join(",", result.UnscheduledDemandKeys)
            + "；blocked=" + string.Join(" || ", constraints.Phase2BlockedDetails.Select(kv => kv.Key + "=" + kv.Value))
            + "；notes=" + string.Join(" || ", constraints.TraceNotes.Select(n => n.Key + ":" + n.ReasonCode + ":" + n.Message)));
        var p = pTasks[0];

        // 只落**第一批**（本批净量），其后各批因供给不足不落；需求整体仍标未排。
        var firstBatchQty = plans[0].NetOutputQty;
        Assert.Equal(firstBatchQty, p.Quantity);
        Assert.Contains("P", result.UnscheduledDemandKeys);

        // 时间：P 不得早于 C 批完工。
        var cEnd = Assert.Single(result.ScheduledTasks.Where(t => t.SourceDraftId == "C")).PlannedEndTime;
        Assert.True(p.PlannedStartTime >= cEnd,
            $"P 不得早于子件完工；P.Start={p.PlannedStartTime:O}，C.End={cEnd:O}");

        // 逐边账：只提交实际落定的第一批净量（其后批不占）。
        Assert.Equal(firstBatchQty, constraints.SharedSupplyCommittedByEdge[("P", "C")]);
        Assert.Equal(firstBatchQty, constraints.SharedSupplyConsumedQty["C"]);

        // 第二批失败要留共享供给不足证据，不能静默。
        Assert.Contains(constraints.TraceNotes,
            n => n.ReasonCode == Phase2BlockCodes.SharedSupplyUnreached && n.Key == "P");
    }

    /// <summary>
    /// v2.22 §2.3：前两批（13/13）因共享供给不足失败，**不自动证明**独立后批（12）也失败；
    /// 第三批按自身必要量 24（100×12/50）合法落定，逐边只提交 24，U=38。
    /// </summary>
    [Fact]
    public void 前两批13失败_独立第三批12仍落定()
    {
        var request = Build(childQty: 25m, parentQty: 50m, requiredQty: 100m);
        var constraints = new PhaseOneConstraintBuilder().BuildConstraints(request);
        var result = new PhaseTwoInitialScheduler().Schedule(request, constraints, CancellationToken.None);

        var plans = constraints.ExecutionBatchPlans["P"];
        Assert.True(plans.Count >= 3,
            "P 应至少拆成 3 批，实际 " + plans.Count + " 批：" + string.Join(",", plans.Select(b => b.NetOutputQty)));

        var pTasks = result.ScheduledTasks.Where(t => t.SourceDraftId == "P").ToList();
        Assert.True(pTasks.Count == 1,
            "P 任务数=" + pTasks.Count
            + "；plans=" + string.Join(",", plans.Select(b => b.NetOutputQty))
            + "；notes=" + string.Join(" || ", constraints.TraceNotes.Select(n => n.Key + ":" + n.ReasonCode + ":" + n.Message)));

        // 落定的是**可排的那一批**（12），不是最先失败的两批（13/13）。
        Assert.Equal(12m, pTasks[0].Quantity);
        Assert.Contains("P", result.UnscheduledDemandKeys);

        // 逐边只提交该批实际必要量 24（100×12/50），不是 26、50 或 100。
        Assert.Equal(24m, constraints.SharedSupplyCommittedByEdge[("P", "C")]);
        Assert.Equal(24m, constraints.SharedSupplyConsumedQty["C"]);

        // 失败批必须留共享供给不足证据，不能静默。
        Assert.Contains(constraints.TraceNotes,
            n => n.ReasonCode == Phase2BlockCodes.SharedSupplyUnreached && n.Key == "P");
    }

    private static DomainSolveRequest Build(
        decimal childQty = 20m,
        decimal parentQty = 40m, decimal requiredQty = 40m,
        decimal parentBatchMin = 20m, decimal parentBatchMax = 20m)
        => new()
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = D0,
            PlanningEnd = D0.AddDays(30),
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                Demand("C", ChildMaterial, allocSeq: 1, qty: childQty, seq: 1),
                Demand("P", ParentMaterial, allocSeq: 2, qty: parentQty, seq: 2)
            },
            MaterialRequirementLinks = new List<MaterialRequirementLink>
            {
                new()
                {
                    ConsumerLogicalDemandKey = "P", ProducerLogicalDemandKey = "C", ChildDemandKey = "C",
                    ConsumerMaterialId = ParentMaterial, ProducerMaterialId = ChildMaterial,
                    RequiredQty = requiredQty, ProducerAllocationSequence = 1L, LagMinutes = 0m
                }
            },
            RoutingOperations = new List<RoutingOperation>
            {
                Op(ChildMaterial), Op(ParentMaterial)
            },
            OperationResourceEligibility = new List<OperationResourceEligibility>
            {
                Elig(ChildMaterial, ChildResource), Elig(ParentMaterial, ParentResource)
            },
            MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = ChildMaterial, StageCode = Stage, ProductionDepartmentId = DeptId },
                new() { MaterialId = ParentMaterial, StageCode = Stage, ProductionDepartmentId = DeptId }
            },
            Resources = new List<ResourceDefinition>
            {
                new() { ResourceId = ChildResource, ResourceCode = "RC", FactoryCode = "F1", Capacity = 1m },
                new() { ResourceId = ParentResource, ResourceCode = "RP", FactoryCode = "F1", Capacity = 1m }
            },
            CalendarSlots = new List<ResourceCalendarSlot>
            {
                new() { ResourceId = ChildResource, Start = D0, End = D0.AddHours(1), IsAvailable = true },
                new() { ResourceId = ParentResource, Start = D0, End = D0.AddHours(8), IsAvailable = true }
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
                    new BatchPolicyRuleSnapshot
                    {
                        MaterialId = ChildMaterial, ProductionDepartmentId = DeptId,
                        MinExecutionBatchQty = 20m, MaxExecutionBatchQty = 20m,
                        AllowSplit = false, AllowMerge = false
                    },
                    new BatchPolicyRuleSnapshot
                    {
                        MaterialId = ParentMaterial, ProductionDepartmentId = DeptId,
                        MinExecutionBatchQty = parentBatchMin, MaxExecutionBatchQty = parentBatchMax,
                        AllowSplit = true, AllowMerge = false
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
