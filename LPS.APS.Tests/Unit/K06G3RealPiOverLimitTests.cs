using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;
using RoutingDependency = LPS.APS.Core.Entities.APS.RoutingDependency;
using RoutingOperation = LPS.APS.Core.Entities.APS.RoutingOperation;
using OperationResourceEligibility = LPS.APS.Core.Entities.APS.OperationResourceEligibility;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **G3：PI 合法量门禁对 Stage 基线已占量的两条一致行为**（同一真实三片形状，
/// 只改 `PiStageQuantityBaselines[0].AlreadyCommittedQty`）。
///
/// <para>事实（订单 15893612 / PI 17288733 / 物料 1003465 / 厂 CN）：</para>
/// <list type="bullet">
///   <item>PI 原量 1000、Remaining 1000；</item>
///   <item>Stage 基线 **StageFreeEligibleQty=67**；</item>
///   <item>需求净量 **805 / 128（同 WO 续作切片）+ 67（C 自由片）**。</item>
/// </list>
///
/// <para><b>2号位 2026-12-10 更正</b>：67/0 已撤回、67 归属待 0/5 定性；且 r14939 后 805/128 实为 <b>805/195</b>（128 被 195 取代）。本组 128 为 12-09 交付样本原值，保持不变、仅作对照。
///
/// <para><b>原记录基线 = 67/0</b>（5号位 F5-Q v2.0，2号位 r14911：
/// 位置 `LocationKey=PiInventory` 视为入库待转，Stage 实占按桶计）⇒ 自由 67
/// ⇒ C 自由片 67 可新成批，见 <c>更正基线67_0_C自由片67照排</c>。</para>
///
/// <para><b>旧基线 = 67/67</b>（r14902 撤回标签法后的旧 clamp，**仅作回归对照**）⇒ 自由 0
/// ⇒ C 自由片整条未排、原因 `PI_LEGAL_QTY_OVER_LIMIT`，见
/// <c>旧基线67_67_C自由片67因自由0被拦</c>。判据（v1.8）：上限冲突 ⇒ 降至合法整数、
/// 允许整条未排、**非技术 ERROR**（`Success=true`）。</para>
/// </summary>
public sealed class K06G3RealPiOverLimitTests
{
    private static readonly DateTime D0 = new(2026, 12, 21, 8, 0, 0);
    private const int DeptId = 941;
    private const string Stage = "CN_MACH";
    private const string RouteCode = "NC,研磨,挤丝,清洗,外观检查,出库";
    private const int MaterialId = 1003465;
    private const int ResourceId = 5001;
    private const string Pi = "17288733";

    [Fact]
    public async Task 更正基线67_0_C自由片67照排()
    {
        var request = Build(committed: 0m);
        var result = await new FiniteCapacitySolver().SolveAsync(request);

        Assert.True(result.Success, result.ErrorMessage + "｜" + string.Join(" | ",
            (result.SolveTraceNotes ?? Array.Empty<SolveTraceNote>()).Select(n => n.Key + ":" + n.ReasonCode + ":" + n.Message)));

        // F5-Q v2.0 基线 67/0 ⇒ 自由 67：
        // ① 同 WO 续作切片（805、128）是已存在工单的续作，不占新 PI 自由量 ⇒ 照常排下；
        // ② C 桶自由片（67）从自由 67 里新取 ⇒ 应新成批并逐工序排下，不得未排。
        var s1 = result.FinalTasks.Where(t => t.SourceDraftId == "999725_2321/WO:17288733112043#S1").ToList();
        var s2 = result.FinalTasks.Where(t => t.SourceDraftId == "999725_2321/WO:17288733112043#S2").ToList();
        Assert.NotEmpty(s1);
        Assert.NotEmpty(s2);
        Assert.All(s1, t => Assert.Equal(805m, t.Quantity));
        Assert.All(s2, t => Assert.Equal(128m, t.Quantity));

        // 逐工序合计 67（Phase5 可能跨窗/填隙拆成 34+33 两段，拆批不改变逐工序总量）。
        var free = result.FinalTasks.Where(t => t.SourceDraftId == "999725_2321/FREE").ToList();
        Assert.NotEmpty(free);
        var freeByOp = free.GroupBy(t => t.OperationCode).ToList();
        Assert.Equal(2, freeByOp.Count);
        Assert.All(freeByOp, g => Assert.Equal(67m, g.Sum(t => t.Quantity)));
        Assert.DoesNotContain(result.UnscheduledTasks, u => u.DraftId == "999725_2321/FREE");
    }

    [Fact]
    public async Task 旧基线67_67_C自由片67因自由0被拦()
    {
        var request = Build(committed: 67m);
        var result = await new FiniteCapacitySolver().SolveAsync(request);

        Assert.True(result.Success, result.ErrorMessage + "｜" + string.Join(" | ",
            (result.SolveTraceNotes ?? Array.Empty<SolveTraceNote>()).Select(n => n.Key + ":" + n.ReasonCode + ":" + n.Message)));

        // 旧 clamp 67/67 ⇒ 自由 0：
        // ① 同 WO 续作切片（S1/S2）照排；② C 自由片整条被 PI 合法量门禁拦，不得产 Task。
        var s1 = result.FinalTasks.Where(t => t.SourceDraftId == "999725_2321/WO:17288733112043#S1").ToList();
        var s2 = result.FinalTasks.Where(t => t.SourceDraftId == "999725_2321/WO:17288733112043#S2").ToList();
        Assert.NotEmpty(s1);
        Assert.NotEmpty(s2);
        Assert.All(s1, t => Assert.Equal(805m, t.Quantity));
        Assert.All(s2, t => Assert.Equal(128m, t.Quantity));

        Assert.DoesNotContain(result.FinalTasks, t => t.SourceDraftId == "999725_2321/FREE");

        var freeUnscheduled = result.UnscheduledTasks
            .Where(u => u.DraftId == "999725_2321/FREE")
            .ToList();
        var uns = Assert.Single(freeUnscheduled);
        Assert.Equal(67m, uns.UnscheduledQty);
        Assert.Contains("PI_LEGAL_QTY_OVER_LIMIT", uns.Reason);
    }

    private static LogicalProductionDemand Slice(
        string key, decimal qty, string? startOp, bool isContinuation) => new()
    {
        LogicalDemandKey = key,
        PlanVersionId = 999725,
        DomainKey = "FAMILY_CYL",
        AllocationSequence = 2321,
        DemandKey = "ORDER_15893612_WIP-REC32B-017FI-390_2",
        OrderId = 15893612L,
        IsRootDemand = true,
        BomNo = "102507091",
        MaterialId = MaterialId,
        FactoryId = 2,
        StartStageCode = Stage,
        StartOperationCode = startOp,
        NetOutputQty = qty,
        PlannedProcessQty = qty,
        UOM = "PS",
        ProductionInstructionNo = Pi,
        IsContinuation = isContinuation,
        ContinuationKey = isContinuation ? "CK-999725-17288733112043" : null,
        RouteCode = isContinuation ? RouteCode : null,
        PathId = isContinuation ? 1 : null,
        NoSplitMerge = isContinuation,
        DemandGoal = "INVENTORY_REPLENISHMENT",
        DemandSequence = 2443,
        RequiredAvailableTime = D0.AddDays(10),
        QuantityAuthority = QuantityAuthorityValues.None
    };

    private static DomainSolveRequest Build(decimal committed) => new()
    {
        PlanVersionId = 999725,
        DomainKey = "FAMILY_CYL",
        PlanningStart = D0,
        PlanningEnd = D0.AddDays(90),
        LogicalProductionDemands = new List<LogicalProductionDemand>
        {
            // 真实三片（2号位 S0）：805 A/B（J101）、128 A/B（J102）、67 C（自由片）
            Slice("999725_2321/WO:17288733112043#S1", 805m, "J101", isContinuation: true),
            Slice("999725_2321/WO:17288733112043#S2", 128m, "J102", isContinuation: true),
            Slice("999725_2321/FREE", 67m, null, isContinuation: false)
        },
        PiRemainingFacts = new List<PiRemainingFact>
        {
            new()
            {
                ProductionInstructionNo = Pi,
                MaterialId = MaterialId,
                FactoryId = 2,
                OrderType = string.Empty,
                PiQuantity = 1000m,
                PiReceivedQty = 0m,
                PiRemainingQty = 1000m
            }
        },
        PiStageQuantityBaselines = new List<PiStageQuantityBaseline>
        {
            new()
            {
                ProductionInstructionNo = Pi,
                MaterialId = MaterialId,
                StageCode = Stage,
                StageFreeEligibleQty = 67m,
                AlreadyCommittedQty = committed
            }
        },
        RoutingOperations = new List<RoutingOperation>
        {
            new()
            {
                MaterialId = MaterialId, ProductionDepartmentId = DeptId, RouteCode = RouteCode, PathId = 1,
                OperationCode = "J101", OperationName = "NC", StageCode = Stage, StandardDuration = 185m, SetupTime = 0m
            },
            new()
            {
                MaterialId = MaterialId, ProductionDepartmentId = DeptId, RouteCode = RouteCode, PathId = 1,
                OperationCode = "J102", OperationName = "研磨", StageCode = Stage, StandardDuration = 6.9m, SetupTime = 0m
            }
        },
        RoutingDependencies = new List<RoutingDependency>
        {
            new()
            {
                MaterialId = MaterialId, ProductionDepartmentId = DeptId, RouteCode = RouteCode, PathId = 1,
                FromOperationCode = "J101", ToOperationCode = "J102", DependencyType = "ES", LagTime = 0m
            }
        },
        OperationResourceEligibility = new List<OperationResourceEligibility>
        {
            new()
            {
                MaterialId = MaterialId, ProductionDepartmentId = DeptId, RouteCode = RouteCode,
                OperationCode = "J101", ResourceId = ResourceId, Priority = 1, CapacityFactor = 1m
            },
            new()
            {
                MaterialId = MaterialId, ProductionDepartmentId = DeptId, RouteCode = RouteCode,
                OperationCode = "J102", ResourceId = ResourceId, Priority = 1, CapacityFactor = 1m
            }
        },
        MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
        {
            new() { MaterialId = MaterialId, StageCode = Stage, ProductionDepartmentId = DeptId }
        },
        Resources = new List<ResourceDefinition>
        {
            new() { ResourceId = ResourceId, ResourceCode = "R1", FactoryCode = "CN", Capacity = 1m }
        },
        CalendarSlots = new List<ResourceCalendarSlot>
        {
            new() { ResourceId = ResourceId, Start = D0, End = D0.AddDays(90), IsAvailable = true }
        },
        MaterialConstraints = new List<MaterialAvailabilitySlice>
        {
            new() { AllocationSequence = 1, MaterialId = MaterialId, FactoryId = 2, Quantity = 10000m, AvailableTime = D0 }
        },
        StrategySnapshot = new SolverStrategySnapshot
        {
            Parameters = new FiniteCapacityParameters
            {
                SchedulingDirection = "FORWARD", AllowMerge = false, AllowSplit = true
            },
            BatchPolicies = new[]
            {
                new BatchPolicyRuleSnapshot
                {
                    MaterialId = MaterialId, ProductionDepartmentId = DeptId,
                    MinExecutionBatchQty = 100m, MaxExecutionBatchQty = 1000m,
                    AllowSplit = true, AllowMerge = false
                }
            }
        }
    };
}
