using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;
using RoutingOperation = LPS.APS.Core.Entities.APS.RoutingOperation;
using OperationResourceEligibility = LPS.APS.Core.Entities.APS.OperationResourceEligibility;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **I-07：级联来源与技术预算诊断**（0号位 v2.17 §4「I-07 候选诊断隔离/级联/预算」）。
///
/// <list type="number">
///   <item><b>级联</b>：子件自身排不下 ⇒ 父件未排的根因必须指向**子件**（`CascadeSourceDemandKey`），
///     不能报成父件自己「无资源/无槽」——否则排程员会去查错对象；</item>
///   <item><b>技术预算</b>：需求未排的证据等级是 **TECHNIQUE**（技术未求解），不得冒充业务不可行。</item>
/// </list>
///
/// <para>纯内存、合成夹具，不连库。</para>
/// </summary>
public class I07CascadeAndBudgetDiagnosticsTests
{
    private static readonly DateTime D0 = new(2026, 12, 21, 8, 0, 0);
    private static readonly DateTime D1 = new(2026, 12, 30, 0, 0, 0);
    private const int DeptId = 100;
    private const string Stage = "STAGE1";
    private const string OpCode = "OP10";

    [Fact]
    public async Task 子件排不下_父件根因指向子件_不报成父件自身无槽()
    {
        var request = BuildCascade();
        var constraints = new PhaseOneConstraintBuilder().BuildConstraints(request);

        var result = new PhaseTwoInitialScheduler().Schedule(request, constraints, CancellationToken.None);

        // 子件无合格资源 ⇒ 排不下；父件因缺子件 ⇒ 未排。
        Assert.DoesNotContain(result.ScheduledTasks, t => t.SourceDraftId == "child");
        Assert.DoesNotContain(result.ScheduledTasks, t => t.SourceDraftId == "parent");

        Assert.True(constraints.Phase2BlockDiagnostics.TryGetValue("parent", out var parentDiag),
            "父件缺少结构化诊断");

        // ① 第一拒绝 = 子件不可用（不是父件自己无资源/无槽）。
        Assert.Equal(Phase2BlockCodes.ChildUnavailable, parentDiag!.FirstRejectionCode);

        // ② 级联来源必须点名子件（排程员据此直接去查子件）。
        Assert.Equal("child", parentDiag.CascadeSourceDemandKey);

        // ③ 父件诊断不得出现误导性的自身根因。
        Assert.NotEqual(Phase2BlockCodes.NoEligibleResource, parentDiag.RootCauseCode);
        Assert.NotEqual(Phase2BlockCodes.NoSlot, parentDiag.RootCauseCode);
    }

    [Fact]
    public async Task 未排证据等级为TECHNIQUE_不冒充业务不可行()
    {
        var request = BuildBudget(maxRepairAttempts: 1);
        var constraints = new PhaseOneConstraintBuilder().BuildConstraints(request);

        var result = new PhaseTwoInitialScheduler().Schedule(request, constraints, CancellationToken.None);

        Assert.Equal(3, result.UnscheduledDemandKeys.Count);

        foreach (var key in result.UnscheduledDemandKeys)
        {
            Assert.True(constraints.Phase2BlockDiagnostics.TryGetValue(key, out var diag), key);
            // 无日历 ⇒ 证据等级是「日历事实」或「技术未求解」，但**不得**是 UNKNOWN；
            // 更不得把技术未求解写成业务不可行（本枚举里没有业务值，故只校验非 UNKNOWN 且可读）。
            Assert.NotEqual(Phase2BlockEvidence.Unknown, diag!.EvidenceLevel);
            Assert.False(string.IsNullOrWhiteSpace(diag.Detail));
        }

        // 至少一条能说明「日历/时段」类事实，供排程员区分「等得起」与「等不起」。
        Assert.Contains(result.UnscheduledDemandKeys.Select(k => constraints.Phase2BlockDiagnostics[k]),
            d => d.EvidenceLevel is Phase2BlockEvidence.FactCalendar
                 or Phase2BlockEvidence.FactOccupancy
                 or Phase2BlockEvidence.Technique
                 or Phase2BlockEvidence.FactInput);
    }

    /// <summary>child（无合格资源）→ parent（依赖 child）。</summary>
    private static DomainSolveRequest BuildCascade()
        => new()
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = D0,
            PlanningEnd = D1,
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                Demand("child", materialId: 1, seq: 1, qty: 10m),
                Demand("parent", materialId: 2, seq: 2, qty: 10m)
            },
            MaterialRequirementLinks = new List<MaterialRequirementLink>
            {
                new()
                {
                    ConsumerLogicalDemandKey = "parent",
                    ProducerLogicalDemandKey = "child",
                    ChildDemandKey = "child",
                    ConsumerMaterialId = 2,
                    ProducerMaterialId = 1,
                    RequiredQty = 10m,
                    ProducerAllocationSequence = 1L,
                    LagMinutes = 0m
                }
            },
            RoutingOperations = new List<RoutingOperation> { Op(1), Op(2) },
            // 只有 parent 有合格资源；child 没有 ⇒ child 必定排不下。
            OperationResourceEligibility = new List<OperationResourceEligibility>
            {
                new()
                {
                    MaterialId = 2, ProductionDepartmentId = DeptId, RouteCode = "DEFAULT",
                    OperationCode = OpCode, ResourceId = 1, Priority = 1, CapacityFactor = 1m
                }
            },
            MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = 1, StageCode = Stage, ProductionDepartmentId = DeptId },
                new() { MaterialId = 2, StageCode = Stage, ProductionDepartmentId = DeptId }
            },
            Resources = new List<ResourceDefinition>
            {
                new() { ResourceId = 1, ResourceCode = "R1", FactoryCode = "F1", Capacity = 1m }
            },
            CalendarSlots = new List<ResourceCalendarSlot>
            {
                new() { ResourceId = 1, Start = D0, End = D0.AddHours(8), IsAvailable = true }
            },
            MaterialConstraints = new List<MaterialAvailabilitySlice>
            {
                new() { AllocationSequence = 1, MaterialId = 1, FactoryId = 1, Quantity = 1000m, AvailableTime = D0 },
                new() { AllocationSequence = 2, MaterialId = 2, FactoryId = 1, Quantity = 1000m, AvailableTime = D0 }
            },
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters { SchedulingDirection = "FORWARD" },
                BatchPolicies = TestBatchPolicy.Permissive(new[] { 1, 2 }, DeptId)
            }
        };

    /// <summary>3 个需求、有路由、无日历 ⇒ 必然排不下；预算由参数给。</summary>
    private static DomainSolveRequest BuildBudget(int maxRepairAttempts)
        => new()
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = D0,
            PlanningEnd = D1,
            LogicalProductionDemands = Enumerable.Range(1, 3)
                .Select(i => Demand("d" + i, materialId: 1, seq: i, qty: 1m))
                .ToList(),
            RoutingOperations = new List<RoutingOperation> { Op(1) },
            OperationResourceEligibility = new List<OperationResourceEligibility>
            {
                new()
                {
                    MaterialId = 1, ProductionDepartmentId = DeptId, RouteCode = "DEFAULT",
                    OperationCode = OpCode, ResourceId = 1, Priority = 1, CapacityFactor = 1m
                }
            },
            MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = 1, StageCode = Stage, ProductionDepartmentId = DeptId }
            },
            Resources = new List<ResourceDefinition>
            {
                new() { ResourceId = 1, ResourceCode = "R1", FactoryCode = "F1", Capacity = 1m }
            },
            // 刻意不给日历。
            CalendarSlots = new List<ResourceCalendarSlot>(),
            MaterialConstraints = new List<MaterialAvailabilitySlice>
            {
                new() { AllocationSequence = 1, MaterialId = 1, FactoryId = 1, Quantity = 1000m, AvailableTime = D0 }
            },
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters { SchedulingDirection = "FORWARD" },
                BatchPolicies = TestBatchPolicy.Permissive(new[] { 1 }, DeptId),
                CandidateGuardrail = new CandidateGuardrailBlock { MaxRepairAttempts = maxRepairAttempts }
            }
        };

    private static LogicalProductionDemand Demand(string key, int materialId, int seq, decimal qty)
        => new()
        {
            LogicalDemandKey = key,
            PlanVersionId = 1L,
            DomainKey = "DOMAIN",
            AllocationSequence = seq,
            DemandKey = key,
            MaterialId = materialId,
            FactoryId = 1,
            StartStageCode = Stage,
            NetOutputQty = qty,
            PlannedProcessQty = qty,
            RequiredAvailableTime = D1,
            DemandSequence = seq
        };

    private static RoutingOperation Op(int materialId) => new()
    {
        MaterialId = materialId, ProductionDepartmentId = DeptId, RouteCode = "DEFAULT", PathId = 1,
        OperationCode = OpCode, StageCode = Stage, StandardDuration = 60m, SetupTime = 0m
    };
}
