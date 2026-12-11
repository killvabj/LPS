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
/// **0号位 v2.22 §2.3：非连续失败批的 `SolveAsync` 全链终态**。
///
/// <para>场景：父 P 净量 50、边必要量 100、批方案 13/13/12/12；子件 C 可供 25。
/// 前两批 13 各自需要 26 ⇒ 共享供给不足；第三批 12 只需 24 ⇒ **独立可排**。</para>
///
/// <para>要钉住的两件事：</para>
/// <list type="number">
///   <item>独立后批**不得被误拒** —— 必须真的落下一个 12 的任务；</item>
///   <item>非连续失败集不得打断 P4/P5 的份额闭合 —— 旧实现在这条路上会抛
///     `TaskShare ΣShare 超过 Quantity` / 末端构成缺口。</item>
/// </list>
/// <para>纯内存、合成夹具，不连库。</para>
/// </summary>
public sealed class K06NonContiguousBatchSolveAsyncTests
{
    private static readonly DateTime D0 = new(2026, 12, 28, 8, 0, 0);
    private const int DeptId = 100;
    private const string Stage = "STAGE1";
    private const string OpCode = "OP10";
    private const int ChildMaterial = 971;
    private const int ParentMaterial = 972;
    private const int ChildResource = 1;
    private const int ParentResource = 2;

    [Fact]
    public async Task 前两批13不足_第三批12独立落定_全链不打断份额闭合()
    {
        var request = Build();
        var result = await new FiniteCapacitySolver().SolveAsync(request);

        Assert.True(result.Success,
            "SolveAsync 失败：" + result.ErrorMessage + "；notes="
            + string.Join(" || ", (result.SolveTraceNotes ?? Array.Empty<SolveTraceNote>())
                .Select(n => n.Key + ":" + n.ReasonCode + ":" + n.Message)));

        var pTasks = result.FinalTasks.Where(t => t.SourceDraftId == "P").ToList();
        Assert.True(pTasks.Count > 0,
            "P 一个任务都没有：非连续失败批后，独立可排的 12 批被误拒。tasks="
            + string.Join(" | ", result.FinalTasks.Select(t => t.SourceDraftId + ":" + t.Quantity)));

        // 落下的必须是**可排的那一批**（12），不是最先失败的 13。
        Assert.All(pTasks, t => Assert.Equal(12m, t.Quantity));

        // 份额闭合：P 的 AllocationShare 总量必须不超过实际落定的 12（不是 50、也不是 26）。
        var pFinalIds = pTasks.Select(t => t.FinalDraftId).ToHashSet(StringComparer.Ordinal);
        var pShares = result.AllocationShares
            .Where(s => pFinalIds.Contains(s.FinalDraftId))
            .ToList();
        if (pShares.Count > 0)
        {
            Assert.True(pShares.Sum(s => s.ComponentQty) <= 12m + 0.001m,
                "P 份额超过实际落定量：Σ=" + pShares.Sum(s => s.ComponentQty));
        }
    }

    /// <summary>
    /// **0号位 v1.53 §4 点名的补强**：同一夹具（13/13/12/12、父 50、子件可供 25）
    /// 必须钉住**实际 U 与子件合法消费**，不能只断言「有 Task 且各 Quantity=12」：
    /// <list type="number">
    ///   <item>合法落定 12，**未排 38**（父总 50 − 12），原因须是业务未排而非技术失败；</item>
    ///   <item>子件 C 合法消费 **24**（12 × 单耗 2），C 产出 25 ⇒ **余 1**；</item>
    ///   <item>失败批的身份与未排原因可追溯（不是只给一个汇总数）。</item>
    /// </list>
    /// </summary>
    [Fact]
    public async Task 前两批13失败_实到U38_子件消费24余1_失败身份可追()
    {
        var request = Build();
        // 手动跑 P1→P5：只为了拿到 `constraints`，直接断**四账上的真实消费**。
        var constraints = new PhaseOneConstraintBuilder().BuildConstraints(request);
        var initial = new PhaseTwoInitialScheduler().Schedule(request, constraints, System.Threading.CancellationToken.None);
        var diagnostics = new PhaseThreeDiagnostics().Diagnose(request, initial, constraints);
        var repair = new PhaseFourLocalRepair().Repair(
            request, initial, diagnostics, constraints, System.Threading.CancellationToken.None);
        var result = new PhaseFiveCompression().Compress(
            request, initial, repair, diagnostics, constraints, System.Threading.CancellationToken.None);

        Assert.True(result.Success, result.ErrorMessage);

        var pTasks = result.FinalTasks.Where(t => t.SourceDraftId == "P").ToList();
        Assert.All(pTasks, t => Assert.Equal(12m, t.Quantity));

        // ① 父 P 未排 38，且是业务未排（带真实原因），不是技术失败。
        var pUnscheduled = result.UnscheduledTasks
            .Where(u => string.Equals(u.DraftId, "P", StringComparison.Ordinal))
            .ToList();
        Assert.NotEmpty(pUnscheduled);
        var pUnscheduledQty = pUnscheduled.Sum(u => u.UnscheduledQty);
        Assert.True(pUnscheduledQty == 38m,
            $"P 未排量期望 38，实际 {pUnscheduledQty}；明细="
            + string.Join(" | ", pUnscheduled.Select(u => $"{u.DraftId}:{u.UnscheduledQty}:{u.Reason}")));
        Assert.All(pUnscheduled, u =>
            Assert.False(string.IsNullOrWhiteSpace(u.Reason), "未排必须带真实原因"));

        // ①-b（0号位 v1.53 §4「所有实际失败批身份和未排原因」可追）：
        //   对外 `Reason` 必须是**稳定机器码**，不得是算法内部中文阶段日志（FULL-04 整改）。
        Assert.All(pUnscheduled, u => Assert.Matches("^[A-Z0-9_]+$", u.Reason));

        // ①-c **末端原需求份额**：落定的 12 必须逐份额回到原需求 P（不是 C、不是整批 50/26）。
        var pFinalIds = pTasks.Select(t => t.FinalDraftId).ToHashSet(StringComparer.Ordinal);
        var pSharesAll = result.AllocationShares
            .Where(s => pFinalIds.Contains(s.FinalDraftId))
            .ToList();
        Assert.NotEmpty(pSharesAll);
        Assert.Equal(12m, pSharesAll.Sum(s => s.ComponentQty));
        Assert.All(pSharesAll, s =>
            Assert.True(s.ComponentQty > 0m, "份额必须为正，不得出现 0/负份额占位"));

        // ② 子件 C：产出 25；被 P 合法消费 24 ⇒ 余 1（不得按整条边 100 消费、也不得消费 26）。
        var cProduced = result.FinalTasks
            .Where(t => t.SourceDraftId == "C")
            .Sum(t => t.Quantity);
        Assert.Equal(25m, cProduced);

        // ③ **子件合法消费 24**：以四账为准（Pegging 是供给归属，不是消费）。
        Assert.Equal(24m, constraints.SharedSupplyConsumedQty.GetValueOrDefault("C"));
        Assert.Equal(24m, constraints.SharedSupplyCommittedByEdge.GetValueOrDefault(("P", "C")));
        Assert.All(
            constraints.SharedSupplyConsumedBySource.Where(kv => kv.Key.ChildKey == "C"),
            kv => Assert.Equal(24m, kv.Value));
        Assert.All(
            constraints.SharedSupplyCommittedByParentSource.Where(kv => kv.Key.Parent == "P" && kv.Key.Child == "C"),
            kv => Assert.Equal(24m, kv.Value));

        // Pegging 记的是「供给归属」：整批 25 挂到 P（不是消费 24）。二者口径不同，不能互相顶替。
        var peggedToP = result.PhysicalPeggingDrafts
            .Where(p => p.UpstreamMaterialId == ChildMaterial && p.DownstreamMaterialId == ParentMaterial)
            .Sum(p => p.Quantity);
        Assert.Equal(25m, peggedToP);
    }

    private static DomainSolveRequest Build()
        => new()
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = D0,
            PlanningEnd = D0.AddDays(30),
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                Demand("C", ChildMaterial, allocSeq: 1, qty: 25m, seq: 1),
                Demand("P", ParentMaterial, allocSeq: 2, qty: 50m, seq: 2)
            },
            MaterialRequirementLinks = new List<MaterialRequirementLink>
            {
                new()
                {
                    ConsumerLogicalDemandKey = "P", ProducerLogicalDemandKey = "C", ChildDemandKey = "C",
                    ConsumerMaterialId = ParentMaterial, ProducerMaterialId = ChildMaterial,
                    RequiredQty = 100m, ProducerAllocationSequence = 1L, LagMinutes = 0m
                }
            },
            RoutingOperations = new List<RoutingOperation> { Op(ChildMaterial), Op(ParentMaterial) },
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
                    AllowSplit = true
                },
                BatchPolicies = new[]
                {
                    new BatchPolicyRuleSnapshot
                    {
                        MaterialId = ChildMaterial, ProductionDepartmentId = DeptId,
                        MinExecutionBatchQty = 25m, MaxExecutionBatchQty = 25m,
                        AllowSplit = false, AllowMerge = false
                    },
                    new BatchPolicyRuleSnapshot
                    {
                        MaterialId = ParentMaterial, ProductionDepartmentId = DeptId,
                        MinExecutionBatchQty = 20m, MaxExecutionBatchQty = 20m,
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
