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
/// **MAT-1「无 MaterialAvailability 行」两类边界**（0号位 裁决 v1.2 §4，2026-12-16）。
///
/// <para>裁决逐字：「真实无必要物料约束时正常继续；有真实必需物料边/供给资格但载体漏失、
/// 时点未证或数量真不足时不得假齐料。**不能凭 AllocationSequence 没有行统一判缺料或齐料**……
/// 使用2号原始需求及来源/边身份、真实生产入口，确认两类正反例；若原实现正确则不改。」</para>
///
/// <para><b>本类全部夹具不含任何 MaterialAvailability 行</b>，走公开 <see cref="FiniteCapacitySolver.SolveAsync"/>
/// （真实生产入口），验证「无行」不是统一判定：</para>
/// <list type="number">
///   <item>正例①：无行 + 无跨物料边 ⇒ 真实无物料约束，正常排下（不得统一判缺料）；</item>
///   <item>正例②：无行 + 真实边 + 子件足量落定 ⇒ 父件正常排下且不早于子件完工
///     （齐套由边下界/共享供给台账证明，不靠 MA 行；不得统一判缺料）；</item>
///   <item>反例③：无行 + 真实边 + 子件无法产出（载体漏失）⇒ 父件不得假齐料，
///     fail-closed `P2_CHILD_UNAVAILABLE`，真实 U；</item>
///   <item>反例④：无行 + 真实边 + 单父数量真不足（60 供 / 80 需，不可拆批）⇒ 不得假齐料，
///     fail-closed `P2_SHARED_SUPPLY_UNREACHED`，真实 U=80。</item>
/// </list>
///
/// <para>机理（静态核证 2026-12-16）：<c>GetMaterialEarliestTime</c> 无行分支的
/// <c>isSufficient=true</c> 只表示「无静态段不足」，不是齐套终判；真实边存在时
/// <c>GetDynamicMaterialFloor</c>（子件未排 ⇒ childUnavailable）、
/// <c>TryApplySharedSupplyFloor</c>（台账按 lineage+Task 事件，不读 MA 行）与
/// P5 硬闸（ComputeLedgerReadyTimes(reportSupplyGaps:true)）仍然生效。</para>
///
/// <para>纯内存、合成夹具，不连库、不跑批。若本类全绿 ⇒ 原实现正确，不改生产码（§2.5）。</para>
/// </summary>
public sealed class Mat1NoRowBoundaryTests
{
    private static readonly DateTime Day = new(2026, 9, 1, 0, 0, 0);
    private static readonly DateTime WindowStart = Day.AddHours(6);
    private static readonly DateTime WindowEnd = Day.AddHours(20);
    private const int DeptId = 100;
    private const int ChildMaterialId = 901;
    private const int ParentMaterialId = 902;
    private const string Stage = "STAGE1";

    [Fact]
    public async Task 无行无边_真实无物料约束_正常排下不统一判缺料()
    {
        var result = await new FiniteCapacitySolver().SolveAsync(Build(
            withChild: false, childCanProduce: false, withEdge: false,
            childQty: 0m, parentQty: 50m, edgeRequired: 0m, parentFixedBatch: false));

        Assert.True(result.Success, $"无物料约束的正常需求不得失败：{result.ErrorMessage}");
        var parent = Assert.Single(result.FinalTasks.Where(t => t.MaterialId == ParentMaterialId));
        Assert.Equal(50m, parent.Quantity);
        Assert.Empty(result.UnscheduledTasks);

        // 不得因「AllocationSequence 没有行」被统一判缺料/缺子件。
        Assert.DoesNotContain(result.SolveTraceNotes,
            n => n.Key == "P"
                 && (n.ReasonCode == "P2_NO_MATERIAL" || n.ReasonCode == "P2_CHILD_UNAVAILABLE"));
    }

    [Fact]
    public async Task 无行有真实边_子件足量_父件正常排下且不早于子件完工()
    {
        var result = await new FiniteCapacitySolver().SolveAsync(Build(
            withChild: true, childCanProduce: true, withEdge: true,
            childQty: 60m, parentQty: 60m, edgeRequired: 60m, parentFixedBatch: false));

        Assert.True(result.Success, $"供给足量的真实边不得失败：{result.ErrorMessage}");

        // 子件 60 必须落定（否则本用例什么都没验到）。
        var child = Assert.Single(result.FinalTasks.Where(t => t.MaterialId == ChildMaterialId));

        // 无 MA 行也不得统一判缺料：父件正常排下。
        var parent = Assert.Single(result.FinalTasks.Where(t => t.MaterialId == ParentMaterialId));
        Assert.Equal(60m, parent.Quantity);
        Assert.DoesNotContain(result.UnscheduledTasks, u => u.DraftId == "P");

        // 齐套时点由真实边（子件 Task 完成）证明：父件不得早于子件完工（lag=0，容差 1 分钟与既有负例同口径）。
        Assert.True(parent.PlannedStartTime >= child.PlannedEndTime.AddMinutes(-1),
            $"父件早于子件完工 {child.PlannedEndTime:O} 开工：{parent.PlannedStartTime:O}（无 MA 行时边下界失效）");

        Assert.DoesNotContain(result.SolveTraceNotes,
            n => n.Key == "P"
                 && (n.ReasonCode == "P2_NO_MATERIAL" || n.ReasonCode == "P2_CHILD_UNAVAILABLE"));
    }

    [Fact]
    public async Task 无行有真实边_子件无法产出载体漏失_父件不得假齐料()
    {
        // 子件需求存在（边两端都在 demand 集合内，Phase1 会建真实边），
        // 但无工艺/资格 ⇒ 产不出任何 Task 载体；又无 MA 行、无 LT-only 时间片。
        var result = await new FiniteCapacitySolver().SolveAsync(Build(
            withChild: true, childCanProduce: false, withEdge: true,
            childQty: 60m, parentQty: 60m, edgeRequired: 60m, parentFixedBatch: false));

        // 子件产不出（本用例前提）。
        Assert.DoesNotContain(result.FinalTasks, t => t.MaterialId == ChildMaterialId);

        // 父件不得因「无 MA 行 ⇒ isSufficient=true」假齐料排下。
        Assert.DoesNotContain(result.FinalTasks, t => t.MaterialId == ParentMaterialId);
        var parentU = Assert.Single(result.UnscheduledTasks.Where(u => u.DraftId == "P"));
        Assert.Equal(60m, parentU.UnscheduledQty);

        // 必须带可定位的「子件载体缺失 ⇒ fail-closed」证据（P5 把 Phase2 结构化根因投影进 TraceNotes）。
        Assert.Contains(result.SolveTraceNotes,
            n => n.Key == "P" && n.ReasonCode == "P2_CHILD_UNAVAILABLE");
    }

    [Fact]
    public async Task 无行有真实边_单父数量真不足_不得假齐料()
    {
        // 子件只产 60；单父需 80、不可拆批 ⇒ 整批拿不到 ⇒ 真阻断（不是两父累计场景）。
        var result = await new FiniteCapacitySolver().SolveAsync(Build(
            withChild: true, childCanProduce: true, withEdge: true,
            childQty: 60m, parentQty: 80m, edgeRequired: 80m, parentFixedBatch: true));

        var child = Assert.Single(result.FinalTasks.Where(t => t.MaterialId == ChildMaterialId));
        Assert.Equal(60m, child.Quantity);

        // 无 MA 行也不得把不足当充足：父件不得整量排下。
        Assert.DoesNotContain(result.FinalTasks, t => t.MaterialId == ParentMaterialId);
        var parentU = Assert.Single(result.UnscheduledTasks.Where(u => u.DraftId == "P"));
        Assert.Equal(80m, parentU.UnscheduledQty);

        // fail-closed 证据：共享供给台账（按 lineage+Task 事件，不读 MA 行）判不可达。
        Assert.Contains(result.SolveTraceNotes,
            n => n.Key == "P"
                 && (n.ReasonCode == "P2_SHARED_SUPPLY_UNREACHED"
                     || n.ReasonCode == "K06_SHARED_SUPPLY_UNREACHED"));
    }

    /// <summary>
    /// 自包含夹具：**不含任何 MaterialAvailability 行**（「无行」是被测条件本身）。
    /// 身份口径与 2号 原始契约一致：LogicalDemandKey/DemandKey、AllocationSequence、
    /// MaterialRequirementLinks（Consumer→Producer 真实边）、DemandSequence 业务顺序。
    /// </summary>
    private static DomainSolveRequest Build(
        bool withChild, bool childCanProduce, bool withEdge,
        decimal childQty, decimal parentQty, decimal edgeRequired, bool parentFixedBatch)
    {
        var demands = new List<LogicalProductionDemand>();
        if (withChild)
        {
            demands.Add(Demand("C", ChildMaterialId, 1L, childQty, 1, Day.AddHours(7).AddMinutes(30)));
        }
        demands.Add(Demand("P", ParentMaterialId, 2L, parentQty, 2, Day.AddHours(12)));

        var links = new List<MaterialRequirementLink>();
        if (withEdge)
        {
            links.Add(new MaterialRequirementLink
            {
                ConsumerLogicalDemandKey = "P",
                ProducerLogicalDemandKey = "C",
                ChildDemandKey = "C",
                ConsumerMaterialId = ParentMaterialId,
                ProducerMaterialId = ChildMaterialId,
                RequiredQty = edgeRequired,
                ProducerAllocationSequence = 1L,
                LagMinutes = 0m
            });
        }

        var ops = new List<RoutingOperation> { Op(ParentMaterialId) };
        var eligs = new List<OperationResourceEligibility> { Elig(ParentMaterialId, 2) };
        var deptContexts = new List<MaterialStageDepartmentContextDto>
        {
            new() { MaterialId = ParentMaterialId, StageCode = Stage, ProductionDepartmentId = DeptId }
        };
        if (withChild)
        {
            // 部门上下文恒在（隔离「无工艺」变量，不混入缺部门口径）。
            deptContexts.Add(new MaterialStageDepartmentContextDto
            { MaterialId = ChildMaterialId, StageCode = Stage, ProductionDepartmentId = DeptId });
            if (childCanProduce)
            {
                ops.Add(Op(ChildMaterialId));
                eligs.Add(Elig(ChildMaterialId, 1));
            }
        }

        var batchPolicies = new List<BatchPolicyRuleSnapshot>();
        if (withChild)
        {
            batchPolicies.Add(new BatchPolicyRuleSnapshot
            {
                MaterialId = ChildMaterialId, ProductionDepartmentId = DeptId,
                MinExecutionBatchQty = childQty, MaxExecutionBatchQty = childQty,
                AllowSplit = true, AllowMerge = false
            });
        }
        batchPolicies.Add(parentFixedBatch
            ? new BatchPolicyRuleSnapshot
            {
                MaterialId = ParentMaterialId, ProductionDepartmentId = DeptId,
                MinExecutionBatchQty = parentQty, MaxExecutionBatchQty = parentQty,
                AllowSplit = false, AllowMerge = false
            }
            : TestBatchPolicy.Permissive(ParentMaterialId, DeptId)[0]);

        return new DomainSolveRequest
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = Day,
            PlanningEnd = Day.AddDays(30),
            LogicalProductionDemands = demands,
            MaterialRequirementLinks = links,
            RoutingOperations = ops,
            OperationResourceEligibility = eligs,
            MaterialStageDepartmentContexts = deptContexts,
            Resources = new List<ResourceDefinition>
            {
                new() { ResourceId = 1, ResourceCode = "R1", FactoryCode = "F1", Capacity = 1m },
                new() { ResourceId = 2, ResourceCode = "R2", FactoryCode = "F1", Capacity = 1m }
            },
            CalendarSlots = new List<ResourceCalendarSlot>
            {
                new() { ResourceId = 1, Start = WindowStart, End = WindowEnd, IsAvailable = true },
                new() { ResourceId = 2, Start = WindowStart, End = WindowEnd, IsAvailable = true }
            },
            ExecutionConstraints = Array.Empty<ExecutionConstraint>(),
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters
                {
                    SchedulingDirection = "BACKWARD",
                    AllowMerge = false,
                    AllowSplit = false
                },
                BatchPolicies = batchPolicies.ToArray(),
                SetupTransitionRules = Array.Empty<SetupTransitionRuleSnapshot>()
            }
        };
    }

    private static LogicalProductionDemand Demand(
        string key, int materialId, long allocSeq, decimal qty, int demandSeq, DateTime due)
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
            RequiredAvailableTime = due,
            DemandSequence = demandSeq,
            QuantityAuthority = QuantityAuthorityValues.None
        };

    private static RoutingOperation Op(int materialId) => new()
    {
        MaterialId = materialId,
        ProductionDepartmentId = DeptId,
        RouteCode = "DEFAULT",
        OperationCode = "OP10",
        StageCode = Stage,
        StandardDuration = 60m,    // 1 分钟/件
        OperationPlanningMode = "FINITE_RESOURCE"
    };

    private static OperationResourceEligibility Elig(int materialId, int resourceId) => new()
    {
        MaterialId = materialId,
        ProductionDepartmentId = DeptId,
        RouteCode = "DEFAULT",
        OperationCode = "OP10",
        ResourceId = resourceId,
        Priority = 1,
        CapacityFactor = 1m
    };
}
