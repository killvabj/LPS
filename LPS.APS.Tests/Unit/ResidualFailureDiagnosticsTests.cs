using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using LPS.APS.Shared.Models;
using Xunit;
using RoutingOperation = LPS.APS.Core.Entities.APS.RoutingOperation;
using OperationResourceEligibility = LPS.APS.Core.Entities.APS.OperationResourceEligibility;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **I-07：合法胜者不得残留失败诊断**（主账 v1.27 I-07）。
///
/// <para>逐字要求：「补实际候选首拒绝/最终根因/真实父源/未知/预算，确保**合法胜者不带残留失败**；
/// 正常落定不残留错误失败诊断」。</para>
///
/// <para>本文件走 Phase2 真实入口（`Schedule` + 真实 `ConstraintContext`），验证：</para>
/// <list type="number">
///   <item>排下的需求**不出现在** `Phase2BlockDiagnostics`；</item>
///   <item>失败的需求出现，且 `FirstRejectionCode`/`RootCauseCode` 为真实 `P2_*` 码而非 `UNKNOWN`；</item>
///   <item>全部成功时诊断集合为空（不凭空造诊断）。</item>
/// </list>
/// </summary>
public class ResidualFailureDiagnosticsTests
{
    private static readonly DateTime D0 = new(2026, 9, 1, 8, 0, 0);
    private static readonly DateTime D1 = new(2026, 9, 30, 0, 0, 0);
    private const int DeptId = 100;

    // ── ① 一成一败：胜者无诊断，失败者有真实码 ──
    [Fact]
    public void 一成一败_胜者不残留失败诊断()
    {
        var request = BuildRequest();
        var constraints = new PhaseOneConstraintBuilder().BuildConstraints(request);

        var result = new PhaseTwoInitialScheduler().Schedule(
            request, constraints, CancellationToken.None);

        Assert.Contains(result.ScheduledTasks, t => t.SourceDraftId == "d_ok");
        Assert.Contains("d_fail", result.UnscheduledDemandKeys);

        // 合法胜者：不得残留任何失败诊断
        Assert.False(constraints.Phase2BlockDiagnostics.ContainsKey("d_ok"),
            "已排下的需求残留了 Phase2 失败诊断");

        // 失败者：必须有结构化诊断，且不是 UNKNOWN
        Assert.True(constraints.Phase2BlockDiagnostics.TryGetValue("d_fail", out var diag),
            "失败需求缺少 Phase2 失败诊断");
        Assert.NotEqual(Phase2BlockCodes.Unknown, diag!.FirstRejectionCode);
        Assert.NotEqual(Phase2BlockCodes.Unknown, diag.RootCauseCode);
    }

    // ── ①b I-07 补证：**多候选**（2 批 / 3 批）全部失败 ⇒ 胜者诊断仍被回填，不被候选隔离吞掉 ──
    [Fact]
    public void 多候选全部失败_胜者诊断仍回填()
    {
        // 夹具自检口径（构造保证 ≥2 个批方案候选）：
        //   数量 120、min 40、max 60 ⇒ 经济参考批数 = ceil(120/60)=2，可成批数上界 = floor(120/40)=3
        //   ⇒ 候选批数 {2,3}（外加基线）都会进 `EnumerateLegalBatchPlanCandidatesWithBudget`。
        //   单件工时 600s、首批最少 40 件 ⇒ 首批就 400min > 日历 6h(360min) ⇒ **每个候选都在第 0 批失败**（零进展）。
        var request = BuildMultiCandidateFailingRequest();
        var constraints = new PhaseOneConstraintBuilder().BuildConstraints(request);

        var result = new PhaseTwoInitialScheduler().Schedule(
            request, constraints, CancellationToken.None);

        Assert.DoesNotContain(result.ScheduledTasks, t => t.SourceDraftId == "d_multi");
        Assert.Contains("d_multi", result.UnscheduledDemandKeys);

        // 关键断言：候选试跑在克隆上下文里跑，胜者那份诊断必须回填到父上下文（否则多候选失败时诊断整体消失）。
        Assert.True(constraints.Phase2BlockDiagnostics.TryGetValue("d_multi", out var diag),
            "多候选全部失败后，胜者的 Phase2 失败诊断被吞掉了");
        Assert.NotEqual(Phase2BlockCodes.Unknown, diag!.FirstRejectionCode);
        Assert.NotEqual(Phase2BlockCodes.Unknown, diag.RootCauseCode);
        Assert.StartsWith("P2_", diag.FirstRejectionCode);
    }

    // ── ② 只有成功需求 ⇒ 诊断集合为空（不凭空造诊断） ──
    [Fact]
    public void 全部成功_诊断集合为空()
    {
        var request = BuildRequest(includeFailingDemand: false);
        var constraints = new PhaseOneConstraintBuilder().BuildConstraints(request);

        var result = new PhaseTwoInitialScheduler().Schedule(
            request, constraints, CancellationToken.None);

        Assert.Contains(result.ScheduledTasks, t => t.SourceDraftId == "d_ok");
        Assert.Empty(constraints.Phase2BlockDiagnostics);
    }

    // ─────────────────────────── 夹具 ───────────────────────────

    /// <summary>
    /// `d_ok`：有 Routing + 唯一合格资源 + 充足日历 ⇒ 排下。
    /// `d_fail`：有 Routing 但**无任何资格行** ⇒ `P2_NO_ELIGIBLE_RESOURCE`。
    /// </summary>
    private static DomainSolveRequest BuildRequest(bool includeFailingDemand = true)
    {
        var demands = new List<LogicalProductionDemand>
        {
            Demand("d_ok", materialId: 1, seq: 1)
        };
        if (includeFailingDemand)
        {
            demands.Add(Demand("d_fail", materialId: 2, seq: 2));
        }

        var ops = new List<RoutingOperation>
        {
            Op(materialId: 1, opCode: "OP10"),
            Op(materialId: 2, opCode: "OP20")     // 有路由、无资格
        };

        return new DomainSolveRequest
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = D0,
            PlanningEnd = D1,
            LogicalProductionDemands = demands,
            RoutingOperations = ops,
            OperationResourceEligibility = new List<OperationResourceEligibility>
            {
                new()
                {
                    MaterialId = 1, ProductionDepartmentId = DeptId, RouteCode = "DEFAULT",
                    OperationCode = "OP10", ResourceId = 1, Priority = 1, CapacityFactor = 1m
                }
            },
            MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = 1, StageCode = "S1", ProductionDepartmentId = DeptId },
                new() { MaterialId = 2, StageCode = "S2", ProductionDepartmentId = DeptId }
            },
            Resources = new List<ResourceDefinition>
            {
                new() { ResourceId = 1, ResourceCode = "R1", FactoryCode = "F1", Capacity = 1m }
            },
            CalendarSlots = new List<ResourceCalendarSlot>
            {
                new() { ResourceId = 1, Start = D0, End = D0.AddHours(72), IsAvailable = true }
            },
            MaterialConstraints = new List<MaterialAvailabilitySlice>
            {
                new() { AllocationSequence = 1, MaterialId = 1, FactoryId = 1, Quantity = 1000m, AvailableTime = D0 },
                new() { AllocationSequence = 1, MaterialId = 2, FactoryId = 1, Quantity = 1000m, AvailableTime = D0 }
            },
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters { SchedulingDirection = "FORWARD" },
                BatchPolicies = TestBatchPolicy.Permissive(new[] { 1, 2 }, DeptId)
            }
        };
    }

    /// <summary>
    /// 多批方案候选都失败的单需求夹具：数量 120 / min 40 / max 60 ⇒ 候选批数 {2,3}；
    /// 单件 600s、日历 6h ⇒ 首批（≥40 件 = 400min）就装不下，所有候选零进展失败。
    /// </summary>
    private static DomainSolveRequest BuildMultiCandidateFailingRequest()
        => new()
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = D0,
            PlanningEnd = D1,
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new()
                {
                    LogicalDemandKey = "d_multi",
                    PlanVersionId = 1L,
                    DomainKey = "DOMAIN",
                    AllocationSequence = 1,
                    DemandKey = "d_multi",
                    MaterialId = 1,
                    FactoryId = 1,
                    StartStageCode = "S1",
                    NetOutputQty = 120m,
                    PlannedProcessQty = 120m,
                    RequiredAvailableTime = D1,
                    DemandSequence = 1
                }
            },
            RoutingOperations = new List<RoutingOperation>
            {
                new()
                {
                    MaterialId = 1, ProductionDepartmentId = DeptId, RouteCode = "DEFAULT",
                    PathId = 1, OperationCode = "OP10", StageCode = "S1",
                    StandardDuration = 600m, SetupTime = 0m
                }
            },
            OperationResourceEligibility = new List<OperationResourceEligibility>
            {
                new()
                {
                    MaterialId = 1, ProductionDepartmentId = DeptId, RouteCode = "DEFAULT",
                    OperationCode = "OP10", ResourceId = 1, Priority = 1, CapacityFactor = 1m
                }
            },
            MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = 1, StageCode = "S1", ProductionDepartmentId = DeptId }
            },
            Resources = new List<ResourceDefinition>
            {
                new() { ResourceId = 1, ResourceCode = "R1", FactoryCode = "F1", Capacity = 1m }
            },
            CalendarSlots = new List<ResourceCalendarSlot>
            {
                // 6h 窗装不下任何首批（40 件 × 600s = 400min > 360min）。
                new() { ResourceId = 1, Start = D0, End = D0.AddHours(6), IsAvailable = true }
            },
            MaterialConstraints = new List<MaterialAvailabilitySlice>
            {
                new() { AllocationSequence = 1, MaterialId = 1, FactoryId = 1, Quantity = 1000m, AvailableTime = D0 }
            },
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters { SchedulingDirection = "FORWARD" },
                BatchPolicies = new[]
                {
                    new BatchPolicyRuleSnapshot
                    {
                        MaterialId = 1, ProductionDepartmentId = DeptId,
                        MinExecutionBatchQty = 40m, MaxExecutionBatchQty = 60m,
                        AllowSplit = true, AllowMerge = false
                    }
                }
            }
        };

    private static LogicalProductionDemand Demand(string key, int materialId, int seq)
        => new()
        {
            LogicalDemandKey = key,
            PlanVersionId = 1L,
            DomainKey = "DOMAIN",
            AllocationSequence = 1,
            DemandKey = key,
            MaterialId = materialId,
            FactoryId = 1,
            StartStageCode = materialId == 1 ? "S1" : "S2",
            NetOutputQty = 1m,
            PlannedProcessQty = 1m,
            RequiredAvailableTime = D1,
            DemandSequence = seq
        };

    private static RoutingOperation Op(int materialId, string opCode)
        => new()
        {
            MaterialId = materialId,
            ProductionDepartmentId = DeptId,
            RouteCode = "DEFAULT",
            PathId = 1,
            OperationCode = opCode,
            StageCode = materialId == 1 ? "S1" : "S2",
            StandardDuration = 3600m,
            SetupTime = 0m
        };
}
