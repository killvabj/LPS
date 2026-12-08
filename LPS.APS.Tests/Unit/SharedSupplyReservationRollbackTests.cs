using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using RoutingOperation = LPS.APS.Core.Entities.APS.RoutingOperation;
using OperationResourceEligibility = LPS.APS.Core.Entities.APS.OperationResourceEligibility;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// 0号位 v2.16 §3 夹具 3（前半）：**A 数量够但资源失败 ⇒ 其共享供给预留必须整体撤销**，
/// B 仍可按自己的必要量消费同一子件的供给。
///
/// <para>几何：X 净 60、单批 T1 完成；A 需 40、B 需 40。
/// A 的合格资源**没有任何日历** ⇒ A 排不下；若 A 的预留泄漏，B 的前缀会变成 80 &gt; 60
/// ⇒ B 被误判缺料。因此「B 能排在 T1 之后」本身就是预留被撤销的证据。</para>
/// </summary>
public sealed class SharedSupplyReservationRollbackTests
{
    private static readonly DateTime Day = new(2026, 12, 8, 0, 0, 0);
    private static readonly DateTime WindowStart = Day.AddHours(6);
    private static readonly DateTime WindowEnd = Day.AddHours(20);
    private const int DeptId = 100;
    private const string Stage = "S1";
    private const string Op = "OP10";
    private const int ChildMaterial = 200;
    private const int FailParentMaterial = 101;
    private const int OkParentMaterial = 102;
    private const int ChildResource = 1;
    private const int FailParentResource = 2;   // 刻意不给日历
    private const int OkParentResource = 3;

    private readonly FiniteCapacitySolver _solver = new();

    [Fact]
    public async Task A资源失败_预留撤销_B仍可在T1后开工()
    {
        var result = await _solver.SolveAsync(Build());
        Assert.True(result.Success, result.ErrorMessage);

        Assert.True(result.FinalTasks.Any(t => t.MaterialId == ChildMaterial),
            "final=" + string.Join(";", result.FinalTasks.Select(t => $"{t.MaterialId}:{t.SourceDraftId}"))
            + " unsched=" + string.Join(";", result.UnscheduledTasks.Select(u => u.DraftId + ":" + u.Reason)));
        var childTask = Assert.Single(result.FinalTasks.Where(t => t.MaterialId == ChildMaterial));
        var t1 = childTask.PlannedEndTime;

        Assert.DoesNotContain(result.FinalTasks, t => t.MaterialId == FailParentMaterial);   // A 排不下
        Assert.Contains(result.UnscheduledTasks, u => u.DraftId == "A");

        var bTask = Assert.Single(result.FinalTasks.Where(t => t.MaterialId == OkParentMaterial));
        Assert.True(bTask.PlannedStartTime >= t1,
            $"B 的开工 {bTask.PlannedStartTime:O} 不得早于 X 完成 {t1:O}");

        // ── 2026-12-04 口径更新（0号位 v2.16 §3 / v2.17 §2「逐父顺序不得新造业务优先级」）──
        //   台账前缀改为按**父件业务顺序**累计：A(seq2)=40、B(seq3)=40 ⇒ B 累计需 80 > X 的 60
        //   ⇒ 台账判 B 不可达并回落旧下界（max 子件完工）+ 留痕，**不是**「A 的预留泄漏」。
        //   因此判据改成：① B 仍被排下且不早于 X 完工（上一条）；② 若出现回落痕，
        //   其数值必须恰为业务顺序累计 (60/80)，不得是重复扣减（如 120/…）的形态。
        var bFallback = result.SolveTraceNotes
            .Where(n => n.ReasonCode == "K06_REQUIRED_QTY_FALLBACK" && n.Key == "B")
            .Select(n => n.Message)
            .ToList();
        if (bFallback.Count > 0)
        {
            Assert.Contains(bFallback, m => m.Contains("K06_SHARED_SUPPLY_UNREACHED(60/80)"));
        }
    }

    /// <summary>
    /// v2.19 §2.3 情形 2：A 预留后零落定 ⇒ 逐父边账**不得出现 A**，B 只提交自己的 40。
    /// 直接读 `ConstraintContext` 两本账（总量 + 逐父边），比只断言「B 排下」更有判别力。
    /// </summary>
    [Fact]
    public void A预留后零落定_逐父边账不记A_B提交40()
    {
        var request = Build();
        var constraints = new PhaseOneConstraintBuilder().BuildConstraints(request);

        var result = new PhaseTwoInitialScheduler().Schedule(request, constraints, CancellationToken.None);

        Assert.DoesNotContain(result.ScheduledTasks, t => t.SourceDraftId == "A");
        Assert.DoesNotContain(constraints.SharedSupplyCommittedByEdge.Keys, k => k.Parent == "A");

        Assert.True(constraints.SharedSupplyCommittedByEdge.TryGetValue(("B", "X"), out var bCommitted),
            "缺少 (B,X) 逐父边提交账");
        Assert.Equal(40m, bCommitted);
        Assert.Equal(40m, constraints.SharedSupplyConsumedQty.GetValueOrDefault("X"));
    }

    private static DomainSolveRequest Build()
    {
        var demands = new List<LogicalProductionDemand>
        {
            Demand("X", ChildMaterial, 1L, 60m, 1),
            Demand("A", FailParentMaterial, 2L, 40m, 2),
            Demand("B", OkParentMaterial, 3L, 40m, 3)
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
                    ConsumerLogicalDemandKey = "A", ProducerLogicalDemandKey = "X",
                    ChildDemandKey = "X", ConsumerMaterialId = FailParentMaterial, ProducerMaterialId = ChildMaterial,
                    RequiredQty = 40m, ProducerAllocationSequence = 1L, LagMinutes = 0m
                },
                new()
                {
                    ConsumerLogicalDemandKey = "B", ProducerLogicalDemandKey = "X",
                    ChildDemandKey = "X", ConsumerMaterialId = OkParentMaterial, ProducerMaterialId = ChildMaterial,
                    RequiredQty = 40m, ProducerAllocationSequence = 1L, LagMinutes = 0m
                }
            },
            RoutingOperations = new List<RoutingOperation>
            {
                Routing(ChildMaterial),
                Routing(FailParentMaterial),
                Routing(OkParentMaterial)
            },
            OperationResourceEligibility = new List<OperationResourceEligibility>
            {
                Elig(ChildMaterial, ChildResource),
                Elig(FailParentMaterial, FailParentResource),
                Elig(OkParentMaterial, OkParentResource)
            },
            MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = ChildMaterial, StageCode = Stage, ProductionDepartmentId = DeptId },
                new() { MaterialId = FailParentMaterial, StageCode = Stage, ProductionDepartmentId = DeptId },
                new() { MaterialId = OkParentMaterial, StageCode = Stage, ProductionDepartmentId = DeptId }
            },
            Resources = new List<ResourceDefinition>
            {
                new() { ResourceId = ChildResource, ResourceCode = "R1", FactoryCode = "F1", Capacity = 1m },
                new() { ResourceId = FailParentResource, ResourceCode = "R2", FactoryCode = "F1", Capacity = 1m },
                new() { ResourceId = OkParentResource, ResourceCode = "R3", FactoryCode = "F1", Capacity = 1m }
            },
            // 只给 R1 与 R3 日历；R2（A 的唯一合格资源）故意无日历 ⇒ A 必然排不下。
            CalendarSlots = new List<ResourceCalendarSlot>
            {
                new() { ResourceId = ChildResource, Start = WindowStart, End = WindowEnd, IsAvailable = true },
                new() { ResourceId = OkParentResource, Start = WindowStart, End = WindowEnd, IsAvailable = true }
            },
            ExecutionConstraints = Array.Empty<ExecutionConstraint>(),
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
                        MinExecutionBatchQty = null, MaxExecutionBatchQty = null,
                        AllowSplit = false, AllowMerge = false
                    },
                    new BatchPolicyRuleSnapshot
                    {
                        MaterialId = FailParentMaterial, ProductionDepartmentId = DeptId,
                        MinExecutionBatchQty = null, MaxExecutionBatchQty = null,
                        AllowSplit = false, AllowMerge = false
                    },
                    new BatchPolicyRuleSnapshot
                    {
                        MaterialId = OkParentMaterial, ProductionDepartmentId = DeptId,
                        MinExecutionBatchQty = null, MaxExecutionBatchQty = null,
                        AllowSplit = false, AllowMerge = false
                    }
                },
                SetupTransitionRules = Array.Empty<SetupTransitionRuleSnapshot>()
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
            RequiredAvailableTime = Day.AddDays(30),
            DemandSequence = seq,
            QuantityAuthority = QuantityAuthorityValues.None
        };

    private static RoutingOperation Routing(int materialId) => new()
    {
        MaterialId = materialId,
        ProductionDepartmentId = DeptId,
        RouteCode = "DEFAULT",
        OperationCode = Op,
        StageCode = Stage,
        StandardDuration = 60m,
        OperationPlanningMode = "FINITE_RESOURCE"
    };

    private static OperationResourceEligibility Elig(int materialId, int resourceId) => new()
    {
        MaterialId = materialId,
        ProductionDepartmentId = DeptId,
        RouteCode = "DEFAULT",
        OperationCode = Op,
        ResourceId = resourceId,
        Priority = 1,
        CapacityFactor = 1m
    };
}
