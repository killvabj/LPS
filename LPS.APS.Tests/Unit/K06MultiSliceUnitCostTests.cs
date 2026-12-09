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
/// **0号位 v2.21 §4：同一 Allocation 多 Slice、非 1:1 单耗、计划投入 vs 净产出**。
///
/// <list type="bullet">
///   <item>① 同 `AllocationSequence` 两行：供给按**两笔**计入总量（不被按比例或取首行吞掉），
///     但逐来源账当前坍缩到同一个 `LINEAGE:{seq}` 键 —— 如实登记，待 2号位 确认「同 Seq 多行是切片还是重复」。</item>
///   <item>② 非 1:1 单耗：子件落 100 件、父边只需 20 ⇒ 逐边只提交 **20**（不是 Task.Quantity 100）。</item>
///   <item>③ 计划投入 ≠ 净产出：子件 Task 净量 50（投入登记 100）⇒ 父需 60 **不得放行**（证明按净量）。</item>
/// </list>
/// <para>纯内存、合成夹具，不连库。</para>
/// </summary>
public sealed class K06MultiSliceUnitCostTests
{
    private static readonly DateTime D0 = new(2026, 12, 26, 8, 0, 0);
    private const int DeptId = 100;
    private const string Stage = "STAGE1";
    private const string OpCode = "OP10";
    private const int ChildMaterial = 961;
    private const int ParentMaterial = 962;
    private const int ChildResource = 1;
    private const int ParentResource = 2;

    // ── ① 同 AllocationSequence 两行（多 Slice）──
    [Fact]
    public void 同AllocationSequence两行_供给按两笔计入总量_逐来源键当前坍缩()
    {
        var request = new DomainSolveRequest
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = D0,
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                Demand("C", ChildMaterial, allocSeq: 1, qty: 20m, seq: 1)
            },
            AllocationLineage = new List<AllocationLineage>
            {
                new()
                {
                    AllocationSequence = 7, DemandKey = "C", MaterialId = ChildMaterial,
                    SupplyType = "INVENTORY", SupplyKey = "SLICE-A", Quantity = 10m,
                    AvailableTime = D0.AddMinutes(30)
                },
                new()
                {
                    AllocationSequence = 7, DemandKey = "C", MaterialId = ChildMaterial,
                    SupplyType = "INVENTORY", SupplyKey = "SLICE-B", Quantity = 10m,
                    AvailableTime = D0.AddMinutes(60)
                }
            }
        };

        var timeline = SharedSupplyLedger.BuildTimelineForDemand(request, null, "C");

        // 两笔都在账上（不取首行、不按比例）。
        Assert.Equal(2, timeline.Count);
        Assert.Equal(20m, timeline.Sum(e => e.Qty));
        Assert.Equal(D0.AddMinutes(30), timeline[0].At);
        Assert.Equal(D0.AddMinutes(60), timeline[1].At);

        // ── 0号位 v2.24 §2.3（2026-12-08 已修）：同 Seq 多行**不再坍缩**成同一个来源键 ──
        //   旧行为：两笔都记 `LINEAGE:7`，四账里是同一来源、同一事件 ⇒ 谁占的、什么时候到全混。
        //   现行为：同 seq 出现多行时加 `#{序号}` 后缀；唯一 seq 仍保持 `LINEAGE:{seq}`（零回归）。
        var allocated = SharedSupplyLedger.AllocateRange(timeline, skipQty: 0m, takeQty: 20m);
        Assert.Equal(20m, allocated.Sum(a => a.Qty));
        Assert.Equal(2, allocated.Select(a => a.SourceId).Distinct().Count());
        Assert.Equal("LINEAGE:7#0", allocated[0].SourceId);
        Assert.Equal("LINEAGE:7#1", allocated[1].SourceId);
    }

    /// <summary>
    /// 唯一 seq 的情形保持原键 `LINEAGE:{seq}` —— 这条是「零回归」的护栏：
    /// 现网绝大多数需求每 seq 只有一行，它们的四账键**一个字都不能变**。
    /// </summary>
    [Fact]
    public void 唯一AllocationSequence_来源键保持原样()
    {
        var request = new DomainSolveRequest
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = D0,
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                Demand("C", ChildMaterial, allocSeq: 1, qty: 20m, seq: 1)
            },
            AllocationLineage = new List<AllocationLineage>
            {
                new()
                {
                    AllocationSequence = 7, DemandKey = "C", MaterialId = ChildMaterial,
                    SupplyType = "INVENTORY", SupplyKey = "SLICE-A", Quantity = 20m,
                    AvailableTime = D0.AddMinutes(30)
                }
            }
        };

        var timeline = SharedSupplyLedger.BuildTimelineForDemand(request, null, "C");

        var only = Assert.Single(timeline);
        Assert.Equal("LINEAGE:7", only.SourceId);
    }

    // ── ② 非 1:1 单耗：子件 100 件、父边只需 20 ──
    [Fact]
    public void 子件落100件_父边只需20_逐边只提交20()
    {
        var request = Build(childQty: 100m, parentQty: 20m, requiredQty: 20m, childBatchMax: 100m);
        var constraints = new PhaseOneConstraintBuilder().BuildConstraints(request);
        var result = new PhaseTwoInitialScheduler().Schedule(request, constraints, CancellationToken.None);

        var pTasks = result.ScheduledTasks.Where(t => t.SourceDraftId == "P").ToList();
        Assert.True(pTasks.Count == 1,
            "P 任务数=" + pTasks.Count + "；blocked="
            + string.Join(" || ", constraints.Phase2BlockedDetails.Select(kv => kv.Key + "=" + kv.Value)));
        Assert.Equal(20m, pTasks[0].Quantity);

        // 逐边提交按 **RequiredQty 20**，不是子件 Task 数量 100、也不是按比例摊。
        Assert.Equal(20m, constraints.SharedSupplyCommittedByEdge[("P", "C")]);
        Assert.Equal(20m, constraints.SharedSupplyConsumedQty["C"]);
        // 子件仍完整生产 100（生产量与需求承接量分开记）。
        var c = Assert.Single(result.ScheduledTasks.Where(t => t.SourceDraftId == "C"));
        Assert.Equal(100m, c.Quantity);
    }

    // ── ③ 计划投入 ≠ 净产出：子件净量 50、投入 100 ⇒ 父需 60 不得放行 ──
    [Fact]
    public void 子件净量50投入100_父需60_不得放行()
    {
        var request = Build(childQty: 50m, parentQty: 60m, requiredQty: 60m, childBatchMax: 50m,
            childPlannedProcessQty: 100m);
        var constraints = new PhaseOneConstraintBuilder().BuildConstraints(request);
        var result = new PhaseTwoInitialScheduler().Schedule(request, constraints, CancellationToken.None);

        Assert.DoesNotContain(result.ScheduledTasks, t => t.SourceDraftId == "P");
        Assert.Contains(result.UnscheduledDemandKeys, k => k == "P");

        // 要么整需求断在 P2，要么逐批断在批循环 —— 两种出口都必须留共享供给不足证据。
        Assert.True(
            constraints.TraceNotes.Any(n => n.Key == "P" && n.ReasonCode == Phase2BlockCodes.SharedSupplyUnreached)
            || constraints.Phase2BlockedDetails.TryGetValue("P", out var blocked)
               && blocked.Contains(Phase2BlockCodes.SharedSupplyUnreached, StringComparison.Ordinal),
            "缺少 P 的共享供给不足证据：" + string.Join(" || ",
                constraints.TraceNotes.Where(n => n.Key == "P").Select(n => n.ReasonCode)));

        // 账上不因投入 100 多记（P 没落定 ⇒ 不提交任何份额）。
        Assert.Equal(0m, constraints.SharedSupplyConsumedQty.GetValueOrDefault("C"));
    }

    private static DomainSolveRequest Build(
        decimal childQty, decimal parentQty, decimal requiredQty, decimal childBatchMax,
        decimal? childPlannedProcessQty = null)
        => new()
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = D0,
            PlanningEnd = D0.AddDays(30),
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                Demand("C", ChildMaterial, allocSeq: 1, qty: childQty, seq: 1,
                    plannedProcessQty: childPlannedProcessQty),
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
                new() { ResourceId = ChildResource, Start = D0, End = D0.AddHours(2), IsAvailable = true },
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
                    AllowSplit = false
                },
                BatchPolicies = new[]
                {
                    new BatchPolicyRuleSnapshot
                    {
                        MaterialId = ChildMaterial, ProductionDepartmentId = DeptId,
                        MinExecutionBatchQty = childBatchMax, MaxExecutionBatchQty = childBatchMax,
                        AllowSplit = false, AllowMerge = false
                    },
                    new BatchPolicyRuleSnapshot
                    {
                        MaterialId = ParentMaterial, ProductionDepartmentId = DeptId,
                        MinExecutionBatchQty = parentQty, MaxExecutionBatchQty = parentQty,
                        AllowSplit = false, AllowMerge = false
                    }
                }
            }
        };

    private static LogicalProductionDemand Demand(
        string key, int materialId, long allocSeq, decimal qty, int seq, decimal? plannedProcessQty = null)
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
            PlannedProcessQty = plannedProcessQty ?? qty,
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
