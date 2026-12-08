using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using LPS.APS.Shared.Models;
using Xunit;
using RoutingOperation = LPS.APS.Core.Entities.APS.RoutingOperation;
using RoutingDependency = LPS.APS.Core.Entities.APS.RoutingDependency;
using OperationResourceEligibility = LPS.APS.Core.Entities.APS.OperationResourceEligibility;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **M03/M04：B010「PI 契约待核」与真正缺配分流 + 缺基线不默认 0/无限**（v1.31）。
///
/// <para>三格入口级（完整 `SolveAsync`）：</para>
/// <list type="number">
///   <item>C 桶无策略 + PI 权威事实 + Stage 自由量可靠 ⇒ B010 保守成 1 批并正常排下；</item>
///   <item>C 桶无策略 + PI 事实在、但 **Stage 基线缺行** ⇒ `IsPiContractPending`，**不造批**、
///         原因明确登记为待核契约（不是默认 0，也不是无限可用）；</item>
///   <item>C 桶无策略 + Stage 基线在但 `StageFree=0` ⇒ **真实越限**（`PI_LEGAL_QTY_OVER_LIMIT`），
///         与 pending 分开。</item>
/// </list>
/// <para>纯内存，不连库。</para>
/// </summary>
public class M0304PiContractEntryTests
{
    private static readonly DateTime Day = new(2026, 12, 1, 8, 0, 0);
    private const int MaterialId = 1;
    private const int DeptId = 100;
    private const int ResourceId = 900;
    private const string PiNo = "PI-M04";
    private const string Stage = "STAGE1";
    private const decimal Qty = 10m;

    [Fact]
    public async Task 缺策略但PI与Stage基线齐备_B010保守成批并排下()
    {
        var result = await new FiniteCapacitySolver().SolveAsync(
            Build(policyMissing: true, withBaseline: true, stageFree: 100m));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Empty(result.UnscheduledTasks);
        Assert.NotEmpty(result.FinalTasks);
    }

    [Fact]
    public async Task 缺策略且Stage基线缺行_契约待核不造批()
    {
        var result = await new FiniteCapacitySolver().SolveAsync(
            Build(policyMissing: true, withBaseline: false, stageFree: 0m));

        Assert.True(result.Success, result.ErrorMessage);
        var unscheduled = Assert.Single(result.UnscheduledTasks.Where(u => u.DraftId == "D1"));
        Assert.Equal("BATCH_POLICY_MISSING", unscheduled.Reason);
        Assert.Equal(Qty, unscheduled.UnscheduledQty);

        // 明细必须明确「契约待核」而不是默认 0 或无限可用。
        Assert.Contains(result.SolveTraceNotes, n =>
            n.Key == "D1" && n.Message.Contains("B010_PI_QUANTITY_CONTRACT_PENDING"));
    }

    [Fact]
    public async Task 缺策略且Stage自由量为零_真实越限而非契约待核()
    {
        var result = await new FiniteCapacitySolver().SolveAsync(
            Build(policyMissing: true, withBaseline: true, stageFree: 0m));

        Assert.True(result.Success, result.ErrorMessage);
        var unscheduled = Assert.Single(result.UnscheduledTasks.Where(u => u.DraftId == "D1"));
        Assert.Equal("PI_LEGAL_QTY_OVER_LIMIT", unscheduled.Reason);
        Assert.Equal(Qty, unscheduled.UnscheduledQty);
        Assert.DoesNotContain(result.SolveTraceNotes, n =>
            n.Key == "D1" && n.Message.Contains("B010_PI_QUANTITY_CONTRACT_PENDING"));
    }

    // ─────────────────────────── 夹具 ───────────────────────────

    private static DomainSolveRequest Build(bool policyMissing, bool withBaseline, decimal stageFree)
    {
        return new DomainSolveRequest
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = Day,
            PlanningEnd = Day.AddDays(30),
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new()
                {
                    LogicalDemandKey = "D1", PlanVersionId = 1L, DomainKey = "DOMAIN",
                    AllocationSequence = 1, DemandKey = "D1",
                    MaterialId = MaterialId, FactoryId = 1,
                    StartStageCode = Stage,
                    ProductionInstructionNo = PiNo,
                    NetOutputQty = Qty, PlannedProcessQty = Qty,
                    RequiredAvailableTime = Day.AddDays(20), DemandSequence = 1
                    // RouteCode/PathId 留空 ⇒ C 桶
                }
            },
            RoutingOperations = new List<RoutingOperation>
            {
                new()
                {
                    MaterialId = MaterialId, ProductionDepartmentId = DeptId,
                    RouteCode = "RT", PathId = 1,
                    OperationCode = "OP10", StageCode = Stage,
                    StandardDuration = 3600m, OperationPlanningMode = "FINITE_RESOURCE"
                }
            },
            RoutingDependencies = Array.Empty<RoutingDependency>(),
            OperationResourceEligibility = new List<OperationResourceEligibility>
            {
                new()
                {
                    MaterialId = MaterialId, ProductionDepartmentId = DeptId,
                    RouteCode = "RT", PathId = 1,
                    OperationCode = "OP10", ResourceId = ResourceId,
                    Priority = 1, CapacityFactor = 1m
                }
            },
            MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = MaterialId, StageCode = Stage, ProductionDepartmentId = DeptId }
            },
            Resources = new List<ResourceDefinition>
            {
                new() { ResourceId = ResourceId, ResourceCode = "R900", FactoryCode = "F1", Capacity = 1m }
            },
            CalendarSlots = new List<ResourceCalendarSlot>
            {
                new() { ResourceId = ResourceId, Start = Day, End = Day.AddDays(30), IsAvailable = true }
            },
            ExecutionConstraints = Array.Empty<ExecutionConstraint>(),
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters
                {
                    SchedulingDirection = "FORWARD", AllowMerge = false, AllowSplit = false
                },
                // C 桶三态载体（在 StrategySnapshot 上）：缺策略必须是「已覆盖 + Missing」。
                BatchPolicyStates = new[]
                {
                    new BatchPolicyStateSnapshot
                    {
                        MaterialId = MaterialId,
                        ProductionDepartmentId = DeptId,
                        State = policyMissing ? BatchPolicyState.Missing : BatchPolicyState.Valid,
                        MatchSource = "TEST"
                    }
                },
                BatchPolicies = policyMissing
                    ? Array.Empty<BatchPolicyRuleSnapshot>()
                    : new[]
                    {
                        new BatchPolicyRuleSnapshot
                        {
                            MaterialId = MaterialId,
                            ProductionDepartmentId = DeptId,
                            MinExecutionBatchQty = null,
                            MaxExecutionBatchQty = null,
                            AllowSplit = false,
                            AllowMerge = false
                        }
                    },
                SetupTransitionRules = Array.Empty<SetupTransitionRuleSnapshot>()
            },
            PiRemainingFacts = new List<PiRemainingFact>
            {
                new()
                {
                    ProductionInstructionNo = PiNo,
                    MaterialId = MaterialId,
                    FactoryId = 1,
                    OrderType = "MTS",
                    PiQuantity = 100m,
                    PiReceivedQty = 90m,
                    PiRemainingQty = 10m
                }
            },
            PiStageQuantityBaselines = withBaseline
                ? new List<PiStageQuantityBaseline>
                {
                    new()
                    {
                        ProductionInstructionNo = PiNo,
                        MaterialId = MaterialId,
                        StageCode = Stage,
                        StageFreeEligibleQty = stageFree,
                        AlreadyCommittedQty = 0m
                    }
                }
                : new List<PiStageQuantityBaseline>()
        };
    }
}
