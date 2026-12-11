using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;
using OperationResourceEligibility = LPS.APS.Core.Entities.APS.OperationResourceEligibility;
using RoutingDependency = LPS.APS.Core.Entities.APS.RoutingDependency;
using RoutingOperation = LPS.APS.Core.Entities.APS.RoutingOperation;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **2026-12-11 P1 索引化回归**：`BuildConstraints` 把「起点工序 → Stage」由逐需求全表扫
/// 改为一次性索引（`BuildStartStageLookup`），并逐物料缓存路径图。
///
/// <para><b>本条钉什么</b>：索引化**不得**改变 Stage 范围（P1-06 起点裁剪）的判定结果。夹具刻意造出
/// 「**同一工序码出现在两个 Stage**」——这正是原实现需要「同码跨 Stage 用 StartStageCode 收窄」的形态，
/// 也是索引若按单键归并就会判错的那一类。</para>
///
/// <para><b>判别力</b>：A/B 两条只差 `StartStageCode`，期望范围必须是**不同**集合；
/// 若索引把 `OP20` 两个候选合并成一个，A 会退化成 B 的结果，断言立即失败。</para>
/// </summary>
public class K06P1StartStageIndexTests
{
    private static readonly DateTime Day = new(2026, 9, 1);

    private const int MaterialId = 1;
    private const int FactoryId = 1;
    private const string Route = "DEFAULT";
    private const int Path = 1;

    private const string S1 = "STAGE1";
    private const string S2 = "STAGE2";
    private const string S3 = "STAGE3";
    private const string S4 = "STAGE4";

    private const int Dept1 = 101;
    private const int Dept2 = 102;
    private const int Dept3 = 103;
    private const int Dept4 = 104;

    /// <summary>
    /// A｜起点工序 `OP20` 在 S2 与 S3 各有一行；`StartStageCode=S3` 收窄后
    /// ⇒ 范围只能是 **{S3, S4}**（S2 已完工，不参与本次求解）。
    /// </summary>
    [Fact]
    public void A1_同码跨Stage_按StartStage收窄_只留该Stage及后继()
    {
        var context = new PhaseOneConstraintBuilder().BuildConstraints(
            BuildRequest(Demand("D-A", startOp: "OP20", startStage: S3)));

        var stages = context.EffectiveStages[MaterialId];
        Assert.Equal(new[] { S3, S4 }, stages.OrderBy(s => s, StringComparer.Ordinal).ToArray());
    }

    /// <summary>
    /// B｜同一夹具、只把 `StartStageCode` 换成 S2 ⇒ 范围必须是 **{S2, S3, S4}**。
    /// 与 A 互为对照：证明「收窄」真的按 StartStageCode 生效，而不是碰巧。
    /// </summary>
    [Fact]
    public void A2_同一工序码_StartStage不同_范围不同()
    {
        var context = new PhaseOneConstraintBuilder().BuildConstraints(
            BuildRequest(Demand("D-B", startOp: "OP20", startStage: S2)));

        var stages = context.EffectiveStages[MaterialId];
        Assert.Equal(new[] { S2, S3, S4 }, stages.OrderBy(s => s, StringComparer.Ordinal).ToArray());
    }

    /// <summary>
    /// C｜无起点信息（新单）⇒ 整条链都在范围内：{S1, S2, S3, S4}。
    /// 负对照：证明上面两条的「变少」来自起点裁剪，不是被索引误裁。
    /// </summary>
    [Fact]
    public void A3_无起点信息_整条链都在范围内()
    {
        var context = new PhaseOneConstraintBuilder().BuildConstraints(
            BuildRequest(Demand("D-C", startOp: null, startStage: null)));

        var stages = context.EffectiveStages[MaterialId];
        Assert.Equal(new[] { S1, S2, S3, S4 }, stages.OrderBy(s => s, StringComparer.Ordinal).ToArray());
    }

    /// <summary>
    /// D｜同物料两条需求、起点不同（一条无起点、一条从 S3 起）⇒ 物料级范围是**并集**（四个都在）。
    /// 这条专门钉「逐物料缓存的路径图不得让第二条需求把第一条的范围冲掉」。
    /// </summary>
    [Fact]
    public void A4_同物料多需求_起点不同_范围为并集()
    {
        var context = new PhaseOneConstraintBuilder().BuildConstraints(
            BuildRequest(
                Demand("D-D1", startOp: null, startStage: null),
                Demand("D-D2", startOp: "OP20", startStage: S3)));

        var stages = context.EffectiveStages[MaterialId];
        Assert.Equal(new[] { S1, S2, S3, S4 }, stages.OrderBy(s => s, StringComparer.Ordinal).ToArray());
    }

    // ════════════════════════════════════════════════════════════════════

    private static LogicalProductionDemand Demand(string key, string? startOp, string? startStage)
        => new()
        {
            LogicalDemandKey = key,
            PlanVersionId = 1L,
            DomainKey = "DOMAIN",
            AllocationSequence = 1,
            DemandKey = key,
            OrderId = 1001,
            MaterialId = MaterialId,
            FactoryId = FactoryId,
            StartOperationCode = startOp,
            StartStageCode = startStage,
            NetOutputQty = 1m,
            PlannedProcessQty = 1m,
            RequiredAvailableTime = Day.AddDays(20),
            DemandSequence = 1
        };

    /// <summary>
    /// 链 S1 → S2 → S3 → S4；工序行 **OP20 同时出现在 S2 与 S3**（部门不同），
    /// 依赖按部门消解端点，构成两段同码边。
    /// </summary>
    private static DomainSolveRequest BuildRequest(params LogicalProductionDemand[] demands)
        => new()
        {
            PlanVersionId = 1,
            ScheduleRunId = 42,
            DomainKey = "DOMAIN",
            PlanningStart = Day,
            PlanningEnd = Day.AddDays(30),

            LogicalProductionDemands = demands.ToList(),

            StageSequenceChains = new List<StageSequenceChain>
            {
                new()
                {
                    MaterialId = MaterialId,
                    Stages = new List<StageSequenceStep>
                    {
                        Step(S1, 1), Step(S2, 2), Step(S3, 3), Step(S4, 4)
                    }
                }
            },

            StageLeadTimes = new List<StageLeadTimeFact>(),

            RoutingOperations = new List<RoutingOperation>
            {
                Op(S1, Dept1, "OP10"),
                Op(S2, Dept2, "OP20"),
                Op(S3, Dept3, "OP20"),   // ← 同码跨 Stage
                Op(S4, Dept4, "OP30")
            },

            RoutingDependencies = new List<RoutingDependency>
            {
                Dep(Dept1, "OP10", "OP20"),   // S1 → S2
                Dep(Dept2, "OP20", "OP20"),   // S2 → S3（from 用部门定位到 S2 的 OP20）
                Dep(Dept3, "OP20", "OP30")    // S3 → S4（同上，定位到 S3）
            },

            OperationResourceEligibility = new List<OperationResourceEligibility>
            {
                Elig(Dept1, "OP10"), Elig(Dept2, "OP20"), Elig(Dept3, "OP20"), Elig(Dept4, "OP30")
            },

            MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = MaterialId, StageCode = S1, ProductionDepartmentId = Dept1 },
                new() { MaterialId = MaterialId, StageCode = S2, ProductionDepartmentId = Dept2 },
                new() { MaterialId = MaterialId, StageCode = S3, ProductionDepartmentId = Dept3 },
                new() { MaterialId = MaterialId, StageCode = S4, ProductionDepartmentId = Dept4 }
            },

            DepartmentWorkWindows = new List<DepartmentWorkWindow>
            {
                new() { FactoryId = FactoryId, DepartmentId = Dept1, Start = Day, End = Day.AddDays(30) },
                new() { FactoryId = FactoryId, DepartmentId = Dept2, Start = Day, End = Day.AddDays(30) },
                new() { FactoryId = FactoryId, DepartmentId = Dept3, Start = Day, End = Day.AddDays(30) },
                new() { FactoryId = FactoryId, DepartmentId = Dept4, Start = Day, End = Day.AddDays(30) }
            }
        };

    private static StageSequenceStep Step(string stage, int seq)
        => new() { StageCode = stage, StageSeq = seq, StageFactoryCode = "F1", StageFactoryId = FactoryId };

    private static RoutingOperation Op(string stage, int dept, string opCode)
        => new()
        {
            MaterialId = MaterialId,
            ProductionDepartmentId = dept,
            RouteCode = Route,
            PathId = Path,
            OperationCode = opCode,
            StageCode = stage,
            StandardDuration = 60m * 60m,
            SetupTime = 0m
        };

    private static RoutingDependency Dep(int dept, string from, string to)
        => new()
        {
            MaterialId = MaterialId,
            ProductionDepartmentId = dept,
            RouteCode = Route,
            PathId = Path,
            FromOperationCode = from,
            ToOperationCode = to,
            DependencyType = "ES",
            LagTime = 0m
        };

    private static OperationResourceEligibility Elig(int dept, string opCode)
        => new()
        {
            MaterialId = MaterialId,
            ProductionDepartmentId = dept,
            RouteCode = Route,
            OperationCode = opCode,
            ResourceId = dept,
            Priority = 1,
            CapacityFactor = 1m
        };
}
