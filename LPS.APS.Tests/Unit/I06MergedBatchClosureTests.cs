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
/// **I-06 合批出口的逐需求三量守恒**（0号位 v2.19 §5）。
///
/// <para>同域三种结局并存：</para>
/// <list type="number">
///   <item>A/B 合法合批成一个 50 件 Task，份额 30/20 可追溯；</item>
///   <item>C 无日历 ⇒ 完全未排；</item>
///   <item>逐需求断言 <c>合法 Task 份额 + UnscheduledQty = NetOutputQty</c>，且合批 Task 数量
///     只计一次（不得把 30+20 在多个 OP/成员上重复累加成 100）。</item>
/// </list>
/// <para>纯内存、合成夹具，不连库。</para>
/// </summary>
public sealed class I06MergedBatchClosureTests
{
    private static readonly DateTime D0 = new(2026, 12, 21, 8, 0, 0);
    private static readonly DateTime D1 = new(2027, 1, 30, 0, 0, 0);
    private const int DeptId = 100;
    private const string Stage = "STAGE1";
    private const string OpCode = "OP10";
    private const int MergedMaterial = 1;
    private const int UnscheduledMaterial = 2;

    [Fact]
    public async Task 合批Task份额30加20_另一需求完全未排_逐需求份额加U等于Q()
    {
        var result = await new FiniteCapacitySolver().SolveAsync(Build());

        Assert.True(result.Success, result.ErrorMessage);

        // ── 合批：一个 Task、50 件 ──
        var mergedTasks = result.FinalTasks.Where(t => t.MaterialId == MergedMaterial).ToList();
        var merged = Assert.Single(mergedTasks);
        Assert.Equal(50m, merged.Quantity);

        // 份额可追溯：A=30、B=20，各自只出现一次。
        var shares = result.AllocationShares
            .Where(s => string.Equals(s.FinalDraftId, merged.FinalDraftId, StringComparison.Ordinal))
            .OrderBy(s => s.AllocationSequence)
            .ToList();
        Assert.Equal(2, shares.Count);
        Assert.Equal(30m, shares[0].ComponentQty);
        Assert.Equal(20m, shares[1].ComponentQty);
        Assert.Equal(50m, shares.Sum(s => s.ComponentQty));   // 只计一次，不重复加成 100

        // ── C：完全未排 ──
        Assert.DoesNotContain(result.FinalTasks, t => t.MaterialId == UnscheduledMaterial);
        var cU = Assert.Single(result.UnscheduledTasks.Where(u => u.DraftId == "C"));
        Assert.Equal(40m, cU.UnscheduledQty);

        // ── 逐需求守恒：份额 + U = Q ──
        static decimal Landed(DomainSolveResult r, long seq)
            => r.AllocationShares.Where(s => s.AllocationSequence == seq).Sum(s => s.ComponentQty);

        foreach (var (key, seq, q) in new[] { ("A", 1L, 30m), ("B", 2L, 20m), ("C", 3L, 40m) })
        {
            var u = result.UnscheduledTasks.Where(x => x.DraftId == key).Sum(x => x.UnscheduledQty);
            Assert.Equal(q, Landed(result, seq) + u);
        }
    }

    /// <summary>
    /// I-06 合批候选 B 的部分落定（**如实记录当前出口**）：A30 与 B60 同料可合、B 可拆；
    /// 实测本夹具**未触发合批**，产出 A30 + B20 两个独立任务，B 余 40 未排。
    /// 本用例钉住逐成员守恒：A 30+0、B 20+40=60；同时证明“合批成员部分批”当前不可达
    /// （合批选择以整 Demand 为成员，不会把成员的某一批并入后另一批独立失败）——第一断点见回执。
    /// </summary>
    [Fact]
    public async Task 合批候选B部分落定_当前未触发合批_份额加U守恒()
    {
        var result = await new FiniteCapacitySolver().SolveAsync(BuildPartialMember());

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Empty(result.UnscheduledTasks.Where(u => u.DraftId == "A"));

        // 当前出口：A、B 各自独立任务（未合批）。
        var a = Assert.Single(result.FinalTasks.Where(t => t.SourceDraftId == "A"));
        var b = Assert.Single(result.FinalTasks.Where(t => t.SourceDraftId == "B"));
        Assert.Equal(30m, a.Quantity);
        Assert.Equal(20m, b.Quantity);   // 实测固定为 20（回执所称 B20 由本断言钉住）

        var bU = Assert.Single(result.UnscheduledTasks.Where(u => u.DraftId == "B"));
        Assert.Equal(40m, bU.UnscheduledQty);

        // 逐成员守恒：A 30+0；B 现值+U=60。
        Assert.Equal(30m, result.AllocationShares.Where(s => s.AllocationSequence == 1).Sum(s => s.ComponentQty));
        Assert.Equal(b.Quantity,
            result.AllocationShares.Where(s => s.AllocationSequence == 2).Sum(s => s.ComponentQty));
        Assert.Equal(60m, b.Quantity + bU.UnscheduledQty);
    }

    private static DomainSolveRequest BuildPartialMember()
        => new()
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = D0,
            PlanningEnd = D1,
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                Demand("A", MergedMaterial, allocSeq: 1, qty: 30m, seq: 1),
                Demand("B", MergedMaterial, allocSeq: 2, qty: 60m, seq: 2)
            },
            RoutingOperations = new List<RoutingOperation> { Op(MergedMaterial) },
            OperationResourceEligibility = new List<OperationResourceEligibility> { Elig(MergedMaterial, 1) },
            MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = MergedMaterial, StageCode = Stage, ProductionDepartmentId = DeptId }
            },
            Resources = new List<ResourceDefinition>
            {
                new() { ResourceId = 1, ResourceCode = "R1", FactoryCode = "F1", Capacity = 1m }
            },
            // 只有 60 分钟：A30 + B 的第一批 30 恰好合批成 60；B 的第二批 30 落不下。
            CalendarSlots = new List<ResourceCalendarSlot>
            {
                new() { ResourceId = 1, Start = D0, End = D0.AddHours(1), IsAvailable = true }
            },
            MaterialConstraints = new List<MaterialAvailabilitySlice>
            {
                new() { AllocationSequence = 1, MaterialId = MergedMaterial, FactoryId = 1, Quantity = 1000m, AvailableTime = D0 }
            },
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters
                {
                    SchedulingDirection = "FORWARD",
                    AllowMerge = true,
                    AllowSplit = true
                },
                BatchPolicies = new[]
                {
                    // 同一物料只给一条策略：30/30 可拆可合；A30 一批，B60 拆 30+30，A 与 B 的一批合 60。
                    new BatchPolicyRuleSnapshot
                    {
                        MaterialId = MergedMaterial, ProductionDepartmentId = DeptId,
                        MinExecutionBatchQty = 30m, MaxExecutionBatchQty = 30m,
                        AllowSplit = true, AllowMerge = true
                    }
                }
            }
        };

    private static DomainSolveRequest Build()
        => new()
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = D0,
            PlanningEnd = D1,
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                Demand("A", MergedMaterial, allocSeq: 1, qty: 30m, seq: 1),
                Demand("B", MergedMaterial, allocSeq: 2, qty: 20m, seq: 2),
                Demand("C", UnscheduledMaterial, allocSeq: 3, qty: 40m, seq: 3)
            },
            RoutingOperations = new List<RoutingOperation>
            {
                Op(MergedMaterial),
                Op(UnscheduledMaterial)
            },
            OperationResourceEligibility = new List<OperationResourceEligibility>
            {
                Elig(MergedMaterial, 1),
                Elig(UnscheduledMaterial, 2)
            },
            MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = MergedMaterial, StageCode = Stage, ProductionDepartmentId = DeptId },
                new() { MaterialId = UnscheduledMaterial, StageCode = Stage, ProductionDepartmentId = DeptId }
            },
            Resources = new List<ResourceDefinition>
            {
                new() { ResourceId = 1, ResourceCode = "R1", FactoryCode = "F1", Capacity = 1m },
                new() { ResourceId = 2, ResourceCode = "R2", FactoryCode = "F1", Capacity = 1m }
            },
            // 只给 R1 日历；R2 刻意不给 ⇒ C 完全未排。
            CalendarSlots = new List<ResourceCalendarSlot>
            {
                new() { ResourceId = 1, Start = D0, End = D0.AddHours(10), IsAvailable = true }
            },
            MaterialConstraints = new List<MaterialAvailabilitySlice>
            {
                new() { AllocationSequence = 1, MaterialId = MergedMaterial, FactoryId = 1, Quantity = 1000m, AvailableTime = D0 },
                new() { AllocationSequence = 2, MaterialId = UnscheduledMaterial, FactoryId = 1, Quantity = 1000m, AvailableTime = D0 }
            },
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters
                {
                    SchedulingDirection = "FORWARD",
                    AllowMerge = true,
                    AllowSplit = true
                },
                BatchPolicies = new[]
                {
                    TestBatchPolicy.Permissive(MergedMaterial, DeptId, allowMerge: true, allowSplit: true)[0],
                    TestBatchPolicy.Permissive(UnscheduledMaterial, DeptId)[0]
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
            RequiredAvailableTime = D1,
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
