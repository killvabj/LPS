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
/// **0号位 v2.20 §3.1：后序父件先提交、前序父件后修复时的总量守恒**。
///
/// <para>合成夹具：子件 C 只产 60（一批）；A（业务第一个父件，需 40）在 P2 因单窗装不下而失败；
/// B（后序父件，需 40）在 P2 先落定并提交 40。P4 修复 A 时：
/// **B 已提交的 40 + A 的 40 = 80 &gt; 供给 60** ⇒ A 不得再整量排下（至多剩余 20，整批要求 40 则不得落）。
/// 只把前缀按业务顺序算而不看后序已提交，会让 A 再拿 40，造成总提交 80。</para>
///
/// <para>纯内存、合成夹具，不连库。</para>
/// </summary>
public sealed class K06LaterCommitConservationTests
{
    private static readonly DateTime Day = new(2026, 12, 12, 0, 0, 0);
    private static readonly DateTime WindowStart = Day.AddHours(6);
    private static readonly DateTime WindowEnd = Day.AddHours(20);
    private const int DeptId = 100;
    private const int ChildMaterial = 921;
    private const int ParentAMaterial = 922;
    private const int ParentBMaterial = 923;
    private const int ChildResource = 1;
    private const int ParentAResource = 2;
    private const int ParentBResource = 3;
    private const string Stage = "STAGE1";
    private const string OpCode = "OP10";

    [Fact]
    public async Task B先提交40_A后修复_供给60_总提交不得超过60()
    {
        var result = await new FiniteCapacitySolver().SolveAsync(Build());

        Assert.True(result.Success, result.ErrorMessage);

        // C：一批 60。
        var c = Assert.Single(result.FinalTasks.Where(t => t.MaterialId == ChildMaterial));
        Assert.Equal(60m, c.Quantity);

        // B：后序父件先落定，提交 40。
        var b = Assert.Single(result.FinalTasks.Where(t => t.MaterialId == ParentBMaterial));
        Assert.Equal(40m, b.Quantity);

        // A：B 已占 40、剩 20，A 整批要 40 ⇒ 不得整量排下（不是「再拿 40 造成 80」）。
        Assert.DoesNotContain(result.FinalTasks, t => t.MaterialId == ParentAMaterial);
        var aU = Assert.Single(result.UnscheduledTasks.Where(u => u.DraftId == "A"));
        Assert.Equal(40m, aU.UnscheduledQty);

        // 必须留「总量守恒闸」证据，不能静默。
        Assert.Contains(result.SolveTraceNotes,
            n => n.Key == "A" && n.ReasonCode == "K06_SHARED_SUPPLY_UNREACHED");

        // 总提交（Task 净量）≤ 供给 60。
        Assert.True(result.FinalTasks.Where(t => t.MaterialId is ParentAMaterial or ParentBMaterial)
                        .Sum(t => t.Quantity) <= 60m,
            "父件总提交超过供给 60：" + string.Join(";",
                result.FinalTasks.Where(t => t.MaterialId is ParentAMaterial or ParentBMaterial)
                    .Select(t => $"{t.MaterialId}:{t.Quantity}@{t.PlannedStartTime:HH:mm}")));
    }

    /// <summary>
    /// 0号位 v2.20 §3.1：同一最小例必须给出**按父边/来源的事务前后账**，不能只断言 A 是否提前。
    /// 直接驱动 P2→P4（同一 `ConstraintContext`）：
    ///   · P2 后：B 落 40 ⇒ `CommittedByEdge[(B,C)]=40`、来源合计 40、C 总消费 40；A 未落；
    ///   · P4 修 A 后：账不动（B=40、A=0），A 无 Task，留 `K06_SHARED_SUPPLY_UNREACHED`，剩余 20。
    /// </summary>
    [Fact]
    public void 同一事务前后账_B已提交40_A修复被拦_A消费0_剩余20()
    {
        var request = Build();
        var constraints = new PhaseOneConstraintBuilder().BuildConstraints(request);

        var p2 = new PhaseTwoInitialScheduler().Schedule(request, constraints, CancellationToken.None);

        // ── 事务前账（P2）──
        var bP2 = Assert.Single(p2.ScheduledTasks.Where(t => t.SourceDraftId == "B"));
        Assert.Equal(40m, bP2.Quantity);
        Assert.DoesNotContain(p2.ScheduledTasks, t => t.SourceDraftId == "A");
        Assert.Equal(40m, constraints.SharedSupplyCommittedByEdge[("B", "C")]);
        Assert.Equal(40m, constraints.SharedSupplyConsumedQty["C"]);
        Assert.Equal(40m, constraints.SharedSupplyConsumedBySource
            .Where(kv => kv.Key.ChildKey == "C").Sum(kv => kv.Value));

        var p4 = new PhaseFourLocalRepair().Repair(request, p2, new DiagnosticsResult(), constraints);

        // ── 事务后账（P4 修 A 失败、整单元回滚）──
        Assert.DoesNotContain(p4.RepairedTasks, t => t.SourceDraftId == "A");
        Assert.DoesNotContain(p4.RepairedTasks, t => t.SourceDraftId == "B");   // 已落定 B 不被重排
        Assert.Equal(40m, constraints.SharedSupplyCommittedByEdge.GetValueOrDefault(("B", "C")));
        Assert.Equal(0m, constraints.SharedSupplyCommittedByEdge.GetValueOrDefault(("A", "C")));
        Assert.Equal(40m, constraints.SharedSupplyConsumedQty.GetValueOrDefault("C"));
        Assert.Equal(20m, 60m - constraints.SharedSupplyConsumedQty.GetValueOrDefault("C"));   // 剩余供给
        Assert.Contains(constraints.TraceNotes,
            n => n.Key == "A" && n.ReasonCode == "K06_SHARED_SUPPLY_UNREACHED");
        // A 需求 40 全部未排（消费 0）；P2 已登记 A 为未排需求。
        Assert.Contains(p2.UnscheduledDemandKeys, k => k == "A");
    }

    /// <summary>
    /// v2.21 §3.1-3：A 允许拆成 20+20（合法独立批）。B 先占 T1 的 40 后，
    /// A 只应落**合法剩余 20**、余 U20；不得因「全边剩余 40」把合法 20 也一并阻断。
    /// </summary>
    [Fact]
    public void A允拆20_后序B占40_供给60_只落合法20_U20()
    {
        var request = Build(splitA: true);
        var constraints = new PhaseOneConstraintBuilder().BuildConstraints(request);

        var p2 = new PhaseTwoInitialScheduler().Schedule(request, constraints, CancellationToken.None);

        // P2：B 先落 40；A 因单窗装不下 40 未落（批方案已登记为 20+20）。
        var bP2 = Assert.Single(p2.ScheduledTasks.Where(t => t.SourceDraftId == "B"));
        Assert.Equal(40m, bP2.Quantity);
        Assert.DoesNotContain(p2.ScheduledTasks, t => t.SourceDraftId == "A");
        Assert.Equal(new[] { 20m, 20m },
            constraints.ExecutionBatchPlans["A"].Select(p => p.NetOutputQty).ToArray());

        var p4 = new PhaseFourLocalRepair().Repair(request, p2, new DiagnosticsResult(), constraints);

        // P4：只落第一个 20 批（B 已占 40，剩 20）；第二个 20 批不落。
        var aTasks = p4.RepairedTasks.Where(t => t.SourceDraftId == "A").ToList();
        Assert.True(aTasks.Count == 1,
            "A 未修复：still=" + string.Join(",", p4.StillUnscheduledKeys)
            + "; notes=" + string.Join(" || ", constraints.TraceNotes
                .Where(n => n.Key == "A").Select(n => n.ReasonCode + "=" + n.Message)));
        var a = aTasks[0];
        Assert.Equal(20m, a.Quantity);
        Assert.Contains("A", p4.StillUnscheduledKeys);

        // 同一账本：A 只提交 20、B 保持 40、总消费恰好 60（逐边）。
        Assert.Equal(20m, constraints.SharedSupplyCommittedByEdge[("A", "C")]);
        Assert.Equal(40m, constraints.SharedSupplyCommittedByEdge[("B", "C")]);
        Assert.Equal(60m, constraints.SharedSupplyConsumedQty["C"]);
        // 时间守恒：A 不得早于 T1 供给事件（C 批完工）。
        var cEnd = Assert.Single(p2.ScheduledTasks.Where(t => t.SourceDraftId == "C")).PlannedEndTime;
        Assert.True(a.PlannedStartTime >= cEnd,
            $"A 不得早于 T1 供给时点；A={a.PlannedStartTime:O}，C.End={cEnd:O}");
        // 第二个单元仍留「总量不足」证据。
        Assert.Contains(constraints.TraceNotes,
            n => n.Key == "A" && n.ReasonCode == "K06_SHARED_SUPPLY_UNREACHED");
    }

    private static DomainSolveRequest Build(bool splitA = false)
        => new()
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = Day,
            PlanningEnd = Day.AddDays(30),
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                Demand("C", ChildMaterial, allocSeq: 1, qty: 60m, seq: 1),
                Demand("A", ParentAMaterial, allocSeq: 2, qty: 40m, seq: 2),
                Demand("B", ParentBMaterial, allocSeq: 3, qty: 40m, seq: 3)
            },
            MaterialRequirementLinks = new List<MaterialRequirementLink>
            {
                Link("A", ParentAMaterial, 40m),
                Link("B", ParentBMaterial, 40m)
            },
            // 三个物料各一个单工序；A 的 R2 只有两段 20 分钟 ⇒ P2 单窗装不下 40，落 P4 跨窗。
            RoutingOperations = new List<RoutingOperation>
            {
                Op(ChildMaterial), Op(ParentAMaterial), Op(ParentBMaterial)
            },
            OperationResourceEligibility = new List<OperationResourceEligibility>
            {
                Elig(ChildMaterial, ChildResource),
                Elig(ParentAMaterial, ParentAResource),
                Elig(ParentBMaterial, ParentBResource)
            },
            MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = ChildMaterial, StageCode = Stage, ProductionDepartmentId = DeptId },
                new() { MaterialId = ParentAMaterial, StageCode = Stage, ProductionDepartmentId = DeptId },
                new() { MaterialId = ParentBMaterial, StageCode = Stage, ProductionDepartmentId = DeptId }
            },
            Resources = new List<ResourceDefinition>
            {
                new() { ResourceId = ChildResource, ResourceCode = "R1", FactoryCode = "F1", Capacity = 1m },
                new() { ResourceId = ParentAResource, ResourceCode = "R2", FactoryCode = "F1", Capacity = 1m },
                new() { ResourceId = ParentBResource, ResourceCode = "R3", FactoryCode = "F1", Capacity = 1m }
            },
            CalendarSlots = new List<ResourceCalendarSlot>
            {
                // C：06:00–07:00，一批 60。
                new() { ResourceId = ChildResource, Start = WindowStart, End = WindowStart.AddHours(1), IsAvailable = true },
                // A：两段 10 分钟（07:00–07:10 / 07:10–07:20），单窗连 20 批也装不下；
                //   P4 的跨窗兜底可把两段拼成 20（供 A 允拆 20 的用例）。
                new() { ResourceId = ParentAResource, Start = Day.AddHours(7), End = Day.AddHours(7).AddMinutes(10), IsAvailable = true },
                new() { ResourceId = ParentAResource, Start = Day.AddHours(7).AddMinutes(10), End = Day.AddHours(7).AddMinutes(20), IsAvailable = true },
                // B：整段窗口 ⇒ P2 直接落定。
                new() { ResourceId = ParentBResource, Start = WindowStart, End = WindowEnd, IsAvailable = true }
            },
            MaterialConstraints = new List<MaterialAvailabilitySlice>
            {
                new() { AllocationSequence = 1, MaterialId = ChildMaterial, FactoryId = 1, Quantity = 1000m, AvailableTime = Day },
                new() { AllocationSequence = 2, MaterialId = ParentAMaterial, FactoryId = 1, Quantity = 1000m, AvailableTime = Day },
                new() { AllocationSequence = 3, MaterialId = ParentBMaterial, FactoryId = 1, Quantity = 1000m, AvailableTime = Day }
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
                        MinExecutionBatchQty = 60m, MaxExecutionBatchQty = 60m,
                        AllowSplit = false, AllowMerge = false
                    },
                    splitA
                        ? new BatchPolicyRuleSnapshot
                        {
                            MaterialId = ParentAMaterial, ProductionDepartmentId = DeptId,
                            MinExecutionBatchQty = 20m, MaxExecutionBatchQty = 20m,
                            AllowSplit = true, AllowMerge = false
                        }
                        : TestBatchPolicy.Permissive(ParentAMaterial, DeptId)[0],
                    TestBatchPolicy.Permissive(ParentBMaterial, DeptId)[0]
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
            RequiredAvailableTime = Day.AddDays(30),
            DemandSequence = seq,
            QuantityAuthority = QuantityAuthorityValues.None
        };

    private static MaterialRequirementLink Link(string parent, int parentMaterial, decimal qty)
        => new()
        {
            ConsumerLogicalDemandKey = parent,
            ProducerLogicalDemandKey = "C",
            ChildDemandKey = "C",
            ConsumerMaterialId = parentMaterial,
            ProducerMaterialId = ChildMaterial,
            RequiredQty = qty,
            ProducerAllocationSequence = 1L,
            LagMinutes = 0m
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
