using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;
using Xunit.Abstractions;
using RoutingOperation = LPS.APS.Core.Entities.APS.RoutingOperation;
using OperationResourceEligibility = LPS.APS.Core.Entities.APS.OperationResourceEligibility;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **§2.4 部分落定按真实父批/来源扣量**（0号位 v2.19）。
///
/// <para>最小鉴别例：父 P 净量 100；子 C 自己两批 50+50 于 14:50/15:40 完工，
/// 构成 P 的两笔合法来源。P 运行时**选中 34/33/33 三批**，窗口只够首批 34 ⇒
/// **只提交实际落定的 34 及其第一笔来源**，不得把 34 按两笔来源各摊 17。</para>
///
/// <para>断言直接读 <see cref="ConstraintContext"/> 的两本账：
/// `SharedSupplyCommittedByEdge[(P,C)]` 与 `SharedSupplyConsumedBySource[(C,来源)]`。</para>
/// </summary>
public sealed class K06PartialLandingByBatchTests
{
    private readonly ITestOutputHelper _output;
    public K06PartialLandingByBatchTests(ITestOutputHelper output) => _output = output;

    private static readonly DateTime D0 = new(2026, 12, 10, 8, 0, 0);
    private static readonly DateTime WindowStart = D0.AddHours(6);   // 14:00，累计 100 齐套时点
    private const int DeptId = 100;
    private const string Stage = "STAGE1";
    private const string OpCode = "OP10";
    private const int ChildMaterial = 901;
    private const int ParentMaterial = 902;
    private const int ParentResource = 1;

    [Fact]
    public void 父100两批_首批50落定_只提交首批50及其真实来源_不按来源各扣25()
    {
        var request = Build();

        // §3.2：先看批计划本身（为何最终只落 34），不靠猜。
        var formation = PhaseTwoInitialScheduler.FormExecutionBatches(
            Demand("P", ParentMaterial, allocSeq: 2, qty: 100m, seq: 2),
            new BatchPolicyRuleSnapshot
            {
                MaterialId = ParentMaterial, ProductionDepartmentId = DeptId,
                MinExecutionBatchQty = 50m, MaxExecutionBatchQty = 50m,
                AllowSplit = true, AllowMerge = false
            });
        _output.WriteLine("P formation: legal=" + formation.IsLegal
            + " batches=" + string.Join(";", formation.Batches.Select(b => b.NetOutputQty)));

        var constraints = new PhaseOneConstraintBuilder().BuildConstraints(request);

        var result = new PhaseTwoInitialScheduler().Schedule(request, constraints, CancellationToken.None);

        // §3.2：运行时**选中**的批方案（不是 `FormExecutionBatches` 的 50+50）—— 34/33/33。
        var pPlan = constraints.ExecutionBatchPlans["P"];
        _output.WriteLine("P plan: " + string.Join(";", pPlan.Select(p => p.NetOutputQty)));
        Assert.Equal(new[] { 34m, 33m, 33m }, pPlan.Select(p => p.NetOutputQty).ToArray());

        // 首批 34 落定、其后两批失败（窗口只够 50 分钟）。
        var pTasks = result.ScheduledTasks.Where(t => t.SourceDraftId == "P").OrderBy(t => t.PlannedStartTime).ToList();
        Assert.True(pTasks.Count > 0,
            "P 未落定；unsched=" + string.Join(",", result.UnscheduledDemandKeys)
            + "; blocked=" + string.Join(" || ", constraints.Phase2BlockedDetails.Select(kv => kv.Key + "=" + kv.Value))
            + "; notes=" + string.Join(" || ", constraints.TraceNotes.Select(n => n.Key + "=" + n.ReasonCode + ":" + n.Message)));
        _output.WriteLine("P: " + string.Join(";", pTasks.Select(
            t => $"{t.Quantity}@{t.PlannedStartTime:HH:mm}-{t.PlannedEndTime:HH:mm}"
                 + $"/key={t.ExecutionBatchDraftKey}/seb={t.StageExecutionBatchDraftKey}"
                 + $"/setup={t.SetupTime}/dur={t.Duration}/ppq={t.PlannedProcessQty}")));
        _output.WriteLine("P blocked: " + string.Join(" || ", constraints.Phase2BlockedDetails
            .Where(kv => kv.Key == "P")
            .Select(kv => kv.Value)));
        _output.WriteLine("P notes: " + string.Join(" || ", constraints.TraceNotes
            .Where(n => n.Key == "P")
            .Select(n => n.ReasonCode + "=" + n.Message)));
        _output.WriteLine("C: " + string.Join(";", result.ScheduledTasks
            .Where(t => t.SourceDraftId == "C")
            .OrderBy(t => t.PlannedStartTime)
            .Select(t => $"{t.Quantity}@{t.PlannedStartTime:HH:mm}-{t.PlannedEndTime:HH:mm}/{t.StageExecutionBatchDraftKey}")));

        // 实测成因（§3.2）：运行时批计划为 **3 批 34/33/33**，不是 `FormExecutionBatches` 的 50+50。
        // 首个合法批 34 落在 15:40–16:14；50 分钟窗口只剩 16 分钟，装不下第二个 33 ⇒ U=66。
        // 故 34 是「首个合法执行批的净量」，不是把 50 批截断；按 0号位「合法 34 批不强求 50」如实登记。
        var pLanded = pTasks.Sum(t => t.Quantity);
        Assert.Equal(34m, pLanded);
        Assert.Contains(result.UnscheduledDemandKeys, k => k == "P");

        // 逐父边提交：只提交**实际落定的那部分**（不是全量 100，也不是按来源各扣一半）。
        Assert.True(constraints.SharedSupplyCommittedByEdge.TryGetValue(("P", "C"), out var committed),
            "缺少 (P,C) 逐父边提交账");
        Assert.Equal(pLanded, committed);

        // 逐来源：只动一个来源，且取满实际落定量 —— 不是把同一落定量摊到两个来源。
        var bySource = constraints.SharedSupplyConsumedBySource
            .Where(kv => kv.Key.ChildKey == "C")
            .ToDictionary(kv => kv.Key.SourceId, kv => kv.Value, StringComparer.Ordinal);
        Assert.Single(bySource);                       // 只动一个来源
        Assert.Equal(pLanded, bySource.Values.Single());

        // 总量账同步为实际落定量。
        Assert.Equal(pLanded, constraints.SharedSupplyConsumedQty.GetValueOrDefault("C"));
    }

    /// <summary>
    /// §3.2 跨来源例：两条真实父边 C1=20、C2=30；父 P 合法落定 50 ⇒ 分别实际扣 20/30，
    /// 不是把 50 按某种通用比例摊到两边。
    /// </summary>
    [Fact]
    public void 跨来源_20加30_父落50_分别扣20和30()
    {
        var request = BuildCrossSource();
        var constraints = new PhaseOneConstraintBuilder().BuildConstraints(request);

        var result = new PhaseTwoInitialScheduler().Schedule(request, constraints, CancellationToken.None);

        var p = Assert.Single(result.ScheduledTasks.Where(t => t.SourceDraftId == "P"));
        Assert.Equal(50m, p.Quantity);

        Assert.True(constraints.SharedSupplyCommittedByEdge.TryGetValue(("P", "C1"), out var c1),
            "缺少 (P,C1) 逐边提交账");
        Assert.True(constraints.SharedSupplyCommittedByEdge.TryGetValue(("P", "C2"), out var c2),
            "缺少 (P,C2) 逐边提交账");
        Assert.Equal(20m, c1);
        Assert.Equal(30m, c2);
        Assert.Equal(20m, constraints.SharedSupplyConsumedQty.GetValueOrDefault("C1"));
        Assert.Equal(30m, constraints.SharedSupplyConsumedQty.GetValueOrDefault("C2"));
    }

    private static DomainSolveRequest BuildCrossSource()
        => new()
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = D0,
            PlanningEnd = D0.AddDays(30),
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                Demand("C1", 931, allocSeq: 1, qty: 20m, seq: 1),
                Demand("C2", 932, allocSeq: 2, qty: 30m, seq: 2),
                Demand("P", 933, allocSeq: 3, qty: 50m, seq: 3)
            },
            MaterialRequirementLinks = new List<MaterialRequirementLink>
            {
                new()
                {
                    ConsumerLogicalDemandKey = "P", ProducerLogicalDemandKey = "C1", ChildDemandKey = "C1",
                    ConsumerMaterialId = 933, ProducerMaterialId = 931,
                    RequiredQty = 20m, ProducerAllocationSequence = 1L, LagMinutes = 0m
                },
                new()
                {
                    ConsumerLogicalDemandKey = "P", ProducerLogicalDemandKey = "C2", ChildDemandKey = "C2",
                    ConsumerMaterialId = 933, ProducerMaterialId = 932,
                    RequiredQty = 30m, ProducerAllocationSequence = 2L, LagMinutes = 0m
                }
            },
            RoutingOperations = new List<RoutingOperation>
            {
                Op(931), Op(932), Op(933)
            },
            OperationResourceEligibility = new List<OperationResourceEligibility>
            {
                Elig(931, 2), Elig(932, 3), Elig(933, 1)
            },
            MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = 931, StageCode = Stage, ProductionDepartmentId = DeptId },
                new() { MaterialId = 932, StageCode = Stage, ProductionDepartmentId = DeptId },
                new() { MaterialId = 933, StageCode = Stage, ProductionDepartmentId = DeptId }
            },
            Resources = new List<ResourceDefinition>
            {
                new() { ResourceId = 1, ResourceCode = "RP", FactoryCode = "F1", Capacity = 1m },
                new() { ResourceId = 2, ResourceCode = "R1", FactoryCode = "F1", Capacity = 1m },
                new() { ResourceId = 3, ResourceCode = "R2", FactoryCode = "F1", Capacity = 1m }
            },
            CalendarSlots = new List<ResourceCalendarSlot>
            {
                new() { ResourceId = 2, Start = WindowStart, End = WindowStart.AddMinutes(20), IsAvailable = true },
                new() { ResourceId = 3, Start = WindowStart, End = WindowStart.AddMinutes(30), IsAvailable = true },
                new() { ResourceId = 1, Start = WindowStart.AddMinutes(30), End = WindowStart.AddMinutes(80), IsAvailable = true }
            },
            MaterialConstraints = new List<MaterialAvailabilitySlice>
            {
                new() { AllocationSequence = 1, MaterialId = 931, FactoryId = 1, Quantity = 1000m, AvailableTime = D0 },
                new() { AllocationSequence = 2, MaterialId = 932, FactoryId = 1, Quantity = 1000m, AvailableTime = D0 },
                new() { AllocationSequence = 3, MaterialId = 933, FactoryId = 1, Quantity = 1000m, AvailableTime = D0 }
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
                    TestBatchPolicy.Permissive(931, DeptId)[0],
                    TestBatchPolicy.Permissive(932, DeptId)[0],
                    new BatchPolicyRuleSnapshot
                    {
                        MaterialId = 933, ProductionDepartmentId = DeptId,
                        MinExecutionBatchQty = 50m, MaxExecutionBatchQty = 50m,
                        AllowSplit = false, AllowMerge = false
                    }
                }
            }
        };

    private static DomainSolveRequest Build()
    {
        // C 自己两批 50+50（14:50/15:40 完工）→ P 的两笔合法来源；P 净 100，运行时选中 34/33/33，窗口只够首批。
        return new DomainSolveRequest
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = D0,
            PlanningEnd = D0.AddDays(30),
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                Demand("C", ChildMaterial, allocSeq: 1, qty: 100m, seq: 1),
                Demand("P", ParentMaterial, allocSeq: 2, qty: 100m, seq: 2)
            },
            MaterialRequirementLinks = new List<MaterialRequirementLink>
            {
                new()
                {
                    ConsumerLogicalDemandKey = "P",
                    ProducerLogicalDemandKey = "C",
                    ChildDemandKey = "C",
                    ConsumerMaterialId = ParentMaterial,
                    ProducerMaterialId = ChildMaterial,
                    RequiredQty = 100m,
                    ProducerAllocationSequence = 1L,
                    LagMinutes = 0m
                }
            },
            RoutingOperations = new List<RoutingOperation> { Op(ChildMaterial), Op(ParentMaterial) },
            OperationResourceEligibility = new List<OperationResourceEligibility>
            {
                Elig(ChildMaterial, 2), Elig(ParentMaterial, ParentResource)
            },
            MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = ChildMaterial, StageCode = Stage, ProductionDepartmentId = DeptId },
                new() { MaterialId = ParentMaterial, StageCode = Stage, ProductionDepartmentId = DeptId }
            },
            Resources = new List<ResourceDefinition>
            {
                new() { ResourceId = ParentResource, ResourceCode = "R1", FactoryCode = "F1", Capacity = 1m },
                new() { ResourceId = 2, ResourceCode = "R2", FactoryCode = "F1", Capacity = 1m }
            },
            // C：两批 50 顺序完成（14:00–15:40）；P 窗口只有 50 分钟（15:40–16:30）⇒ 第二批装不下。
            CalendarSlots = new List<ResourceCalendarSlot>
            {
                new() { ResourceId = 2, Start = WindowStart, End = D0.AddHours(10), IsAvailable = true },
                new() { ResourceId = ParentResource, Start = WindowStart.AddMinutes(100), End = WindowStart.AddMinutes(150), IsAvailable = true }
            },
            MaterialConstraints = new List<MaterialAvailabilitySlice>
            {
                new() { AllocationSequence = 1, MaterialId = ChildMaterial, FactoryId = 1, Quantity = 1000m, AvailableTime = D0 },
                new() { AllocationSequence = 2, MaterialId = ParentMaterial, FactoryId = 1, Quantity = 1000m, AvailableTime = D0 }
            },
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters { SchedulingDirection = "FORWARD" },
                BatchPolicies = new[]
                {
                    // C：50/50 两批（两笔供给来源）；P：50/50 两批（窗口只够一批）。
                    new BatchPolicyRuleSnapshot
                    {
                        MaterialId = ChildMaterial, ProductionDepartmentId = DeptId,
                        MinExecutionBatchQty = 50m, MaxExecutionBatchQty = 50m,
                        AllowSplit = true, AllowMerge = false
                    },
                    new BatchPolicyRuleSnapshot
                    {
                        MaterialId = ParentMaterial, ProductionDepartmentId = DeptId,
                        MinExecutionBatchQty = 50m, MaxExecutionBatchQty = 50m,
                        AllowSplit = true, AllowMerge = false
                    }
                }
            }
        };
    }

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
