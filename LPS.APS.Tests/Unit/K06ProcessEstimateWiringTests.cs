using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;
using RoutingOperation = LPS.APS.Core.Entities.APS.RoutingOperation;
using OperationResourceEligibility = LPS.APS.Core.Entities.APS.OperationResourceEligibility;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **0号位 v2.23 §5：A/B 估时必须在真实本方计算入口被消费，不能只停在计算器单测里。**
///
/// <para>要求原文：「先在既有本方计算入口消费可信剩余 OP 数量×工时秒、按合法 Route/Path/Slice
/// 选择、一次换算，输出计算时长、真实身份、缺参/冲突、估时性质的内部结果；起点未知则只有时长，
/// 没有日期。」</para>
///
/// <list type="bullet">
///   <item>`PhaseTwoInitialScheduler.Schedule` 走一遍真实入口后，`ConstraintContext.DemandProcessEstimates`
///     必须拿到该需求的时长结论；</item>
///   <item>并列身份（不同 SliceKey）⇒ **不求和、不择一**，性质 = `AMBIGUOUS_IDENTITY`；</item>
///   <item>缺参（`RemainingQty=null`）⇒ `UNRESOLVED` 并带具体原因，绝不填 0；</item>
///   <item>结果结构里**没有任何日期字段**——估时只给时长，不得据 `PlanningStart + 时长` 编造完工时间。</item>
/// </list>
/// <para>纯内存、合成夹具，不连库。</para>
/// </summary>
public sealed class K06ProcessEstimateWiringTests
{
    private static readonly DateTime D0 = new(2026, 12, 28, 8, 0, 0);
    private const int DeptId = 100;
    private const string Stage = "STAGE1";
    private const string Op = "OP10";
    private const int Material = 972;
    private const int Resource = 2;

    [Fact]
    public void 真实入口_剩余量乘工时秒_给出时长且不产日期()
    {
        var request = Build(new ProcessEstimateInput
        {
            LogicalDemandKey = "P",
            StageCode = Stage,
            Ops = new List<ProcessEstimateOpInput>
            {
                new() { OperationName = Op, RemainingQty = 10m, DurationSeconds = 60m, Source = ProcessEstimateOpSource.RealOp }
            }
        });

        var constraints = new PhaseOneConstraintBuilder().BuildConstraints(request);
        new PhaseTwoInitialScheduler().Schedule(request, constraints, System.Threading.CancellationToken.None);

        Assert.True(constraints.DemandProcessEstimates.TryGetValue("P", out var est),
            "Phase2 入口没有消费估时：DemandProcessEstimates 无 P 键");
        Assert.True(est.HasDuration);
        Assert.Equal(10m, est.Minutes);          // 10 × 60 秒 = 600 秒 = 10 分钟
        Assert.Equal("FINITE_DURATION", est.Nature);
        Assert.False(est.HasAmbiguousIdentity);
        Assert.Equal(1, est.StageCount);

        // 结果结构里没有任何日期字段 —— 估时不得变成确定时点。
        Assert.DoesNotContain(
            typeof(ProcessEstimateResolver.DemandEstimate).GetProperties(),
            p => p.PropertyType == typeof(DateTime) || p.PropertyType == typeof(DateTime?));
    }

    [Fact]
    public void 并列身份_不求和不择一_性质为AMBIGUOUS()
    {
        var request = Build(
            Row("P", Stage, sliceKey: "S1", op: new ProcessEstimateOpInput
            {
                OperationName = Op, RemainingQty = 10m, DurationSeconds = 60m, Source = ProcessEstimateOpSource.RealOp
            }),
            Row("P", Stage, sliceKey: "S2", op: new ProcessEstimateOpInput
            {
                OperationName = Op, RemainingQty = 20m, DurationSeconds = 60m, Source = ProcessEstimateOpSource.RealOp
            }));

        var constraints = new PhaseOneConstraintBuilder().BuildConstraints(request);
        new PhaseTwoInitialScheduler().Schedule(request, constraints, System.Threading.CancellationToken.None);

        var est = constraints.DemandProcessEstimates["P"];
        Assert.True(est.HasAmbiguousIdentity);
        Assert.False(est.HasDuration);
        Assert.Equal(0m, est.Minutes);           // 不得把 10+20 相加，也不得任取其一
        Assert.Equal("AMBIGUOUS_IDENTITY", est.Nature);
    }

    [Fact]
    public void 缺参_不填0_给UNRESOLVED与具体原因()
    {
        var request = Build(new ProcessEstimateInput
        {
            LogicalDemandKey = "P",
            StageCode = Stage,
            Ops = new List<ProcessEstimateOpInput>
            {
                new() { OperationName = Op, RemainingQty = null, DurationSeconds = 60m, Source = ProcessEstimateOpSource.RealOp }
            }
        });

        var constraints = new PhaseOneConstraintBuilder().BuildConstraints(request);
        new PhaseTwoInitialScheduler().Schedule(request, constraints, System.Threading.CancellationToken.None);

        var est = constraints.DemandProcessEstimates["P"];
        Assert.False(est.HasDuration);
        Assert.Equal(0m, est.Minutes);
        Assert.Equal("UNRESOLVED", est.Nature);
        Assert.Contains(est.Issues, i => i.Contains("OP_REMAINING_NULL", StringComparison.Ordinal));
    }

    // ── 夹具 ─────────────────────────────────────────────────────────────

    private static ProcessEstimateInput Row(string key, string stage, string? sliceKey, ProcessEstimateOpInput op)
        => new()
        {
            LogicalDemandKey = key,
            StageCode = stage,
            SliceKey = sliceKey,
            Ops = new List<ProcessEstimateOpInput> { op }
        };

    private static DomainSolveRequest Build(params ProcessEstimateInput[] estimates)
        => new()
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = D0,
            PlanningEnd = D0.AddDays(30),
            ProcessEstimates = estimates.ToList(),
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new()
                {
                    LogicalDemandKey = "P", PlanVersionId = 1L, DomainKey = "DOMAIN",
                    AllocationSequence = 1, DemandKey = "P", MaterialId = Material, FactoryId = 1,
                    StartStageCode = Stage, NetOutputQty = 10m, PlannedProcessQty = 10m,
                    DemandSequence = 1, RequiredAvailableTime = D0.AddDays(30),
                    QuantityAuthority = QuantityAuthorityValues.None
                }
            },
            RoutingOperations = new List<RoutingOperation>
            {
                new()
                {
                    MaterialId = Material, ProductionDepartmentId = DeptId, RouteCode = "DEFAULT", PathId = 1,
                    OperationCode = Op, StageCode = Stage, StandardDuration = 60m, SetupTime = 0m
                }
            },
            OperationResourceEligibility = new List<OperationResourceEligibility>
            {
                new()
                {
                    MaterialId = Material, ProductionDepartmentId = DeptId, RouteCode = "DEFAULT",
                    OperationCode = Op, ResourceId = Resource, Priority = 1, CapacityFactor = 1m
                }
            },
            MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = Material, StageCode = Stage, ProductionDepartmentId = DeptId }
            },
            Resources = new List<ResourceDefinition>
            {
                new() { ResourceId = Resource, ResourceCode = "RP", FactoryCode = "F1", Capacity = 1m }
            },
            CalendarSlots = new List<ResourceCalendarSlot>
            {
                new() { ResourceId = Resource, Start = D0, End = D0.AddHours(8), IsAvailable = true }
            },
            MaterialConstraints = new List<MaterialAvailabilitySlice>
            {
                new() { AllocationSequence = 1, MaterialId = Material, FactoryId = 1, Quantity = 1000m, AvailableTime = D0 }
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
                        MaterialId = Material, ProductionDepartmentId = DeptId,
                        MinExecutionBatchQty = 10m, MaxExecutionBatchQty = 10m,
                        AllowSplit = false, AllowMerge = false
                    }
                }
            }
        };
}
