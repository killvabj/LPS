using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using LPS.APS.Shared.Models;
using Xunit;
using Xunit.Abstractions;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **跨运行隔离证据**（0号位 v1.5 §2.1：「跨Run/Domain不同输入的诊断身份隔离、求解结果和四账一致
/// 必须独立验证；锁防并发写不等防跨运行串值」）。
///
/// <para>做法：两个**不同 Domain/不同物料/不同数量**的请求，各自先串行跑一遍留基准签名；
/// 再把两者**并发**跑一遍，签名必须与各自基准**逐项一致**（任务身份/时间/数量/资源、
/// 未排键与量、四账合计、份额合计、Success）。</para>
///
/// <para>判别力：若存在跨运行共享可变状态污染（缓存/静态表/诊断参与判定），并发结果会偏离基准。</para>
/// </summary>
public class K06CrossRunIsolationTests
{
    private static readonly DateTime Day = new(2026, 12, 1);

    private readonly ITestOutputHelper _output;

    public K06CrossRunIsolationTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void 两个不同Domain并行求解_结果与各自串行基准逐项一致()
    {
        var requestA = Build(domain: "DOM-A", materialId: 101, resourceId: 201, qty: 5m);
        var requestB = Build(domain: "DOM-B", materialId: 102, resourceId: 202, qty: 7m);

        var seqA = Solve(requestA);
        var seqB = Solve(requestB);

        _output.WriteLine("A:" + Environment.NewLine + seqA);
        _output.WriteLine("B:" + Environment.NewLine + seqB);
        Assert.Contains("Tasks=1", seqA);
        Assert.Contains("Tasks=1", seqB);

        var tasks = new[]
        {
            Task.Run(() => Solve(requestA)),
            Task.Run(() => Solve(requestB))
        };
        Task.WaitAll(tasks);

        Assert.Equal(seqA, tasks[0].Result);
        Assert.Equal(seqB, tasks[1].Result);
    }

    // ── 求解 + 签名 ─────────────────────────────────────────────────────────

    private static string Solve(DomainSolveRequest request)
    {
        var constraints = new PhaseOneConstraintBuilder().BuildConstraints(request);
        var initial = new PhaseTwoInitialScheduler().Schedule(request, constraints, CancellationToken.None);
        var diagnostics = new PhaseThreeDiagnostics().Diagnose(request, initial, constraints);
        var repair = new PhaseFourLocalRepair().Repair(
            request, initial, diagnostics, constraints, CancellationToken.None);
        var result = new PhaseFiveCompression().Compress(
            request, initial, repair, diagnostics, constraints, CancellationToken.None);

        var lines = new List<string>
        {
            $"Success={result.Success}",
            $"Tasks={result.FinalTasks.Count}",
            $"Qty={result.FinalTasks.Sum(t => t.Quantity):G29}",
            $"U={result.UnscheduledTasks.Sum(u => u.UnscheduledQty):G29}"
        };

        foreach (var t in result.FinalTasks
                     .OrderBy(t => t.SourceDraftId, StringComparer.Ordinal)
                     .ThenBy(t => t.OperationCode, StringComparer.Ordinal))
        {
            lines.Add($"T|{t.SourceDraftId}|{t.StageCode}|{t.OperationCode}|{t.Quantity:G29}|"
                      + $"{t.PlannedStartTime:O}|{t.PlannedEndTime:O}|{t.ResourceId}|{t.ExecutionBatchDraftKey}");
        }

        foreach (var u in result.UnscheduledTasks.OrderBy(u => u.DraftId, StringComparer.Ordinal))
        {
            lines.Add($"U|{u.DraftId}|{u.UnscheduledQty:G29}|{u.Reason}");
        }

        lines.Add($"LE|{constraints.SharedSupplyCommittedByEdge.Values.Sum():G29}");
        lines.Add($"LQ|{constraints.SharedSupplyConsumedQty.Values.Sum():G29}");
        lines.Add($"LS|{constraints.SharedSupplyConsumedBySource.Values.Sum():G29}");
        lines.Add($"LP|{constraints.SharedSupplyCommittedByParentSource.Values.Sum():G29}");
        lines.Add($"SH|{result.AllocationShares.Sum(s => s.ComponentQty):G29}");

        return string.Join("\n", lines);
    }

    // ── 夹具 ────────────────────────────────────────────────────────────────

    private static DomainSolveRequest Build(string domain, int materialId, int resourceId, decimal qty)
    {
        const int deptId = 900;
        const string stage = "STAGE1";
        const string op = "OP10";
        const string demandKey = "D1";

        return new DomainSolveRequest
        {
            PlanVersionId = 1,
            DomainKey = domain,
            PlanningStart = Day,
            PlanningEnd = Day.AddDays(10),

            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new()
                {
                    LogicalDemandKey = demandKey,
                    PlanVersionId = 1,
                    DomainKey = domain,
                    AllocationSequence = 1,
                    DemandKey = demandKey,
                    OrderId = 1,
                    MaterialId = materialId,
                    FactoryId = 1,
                    StartStageCode = stage,
                    StartOperationCode = op,
                    NetOutputQty = qty,
                    PlannedProcessQty = qty,
                    RequiredAvailableTime = Day.AddDays(5),
                    DemandSequence = 1
                }
            },

            RoutingOperations = new List<LPS.APS.Core.Entities.APS.RoutingOperation>
            {
                new()
                {
                    MaterialId = materialId,
                    ProductionDepartmentId = deptId,
                    RouteCode = "DEFAULT",
                    PathId = 1,
                    OperationCode = op,
                    StageCode = stage,
                    StandardDuration = 60m * 60m,
                    SetupTime = 0m
                }
            },

            OperationResourceEligibility =
                new List<LPS.APS.Core.Entities.APS.OperationResourceEligibility>
                {
                    new()
                    {
                        MaterialId = materialId,
                        ProductionDepartmentId = deptId,
                        RouteCode = "DEFAULT",
                        OperationCode = op,
                        ResourceId = resourceId,
                        Priority = 1,
                        CapacityFactor = 1m
                    }
                },

            MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = materialId, StageCode = stage, ProductionDepartmentId = deptId }
            },

            Resources = new List<ResourceDefinition>
            {
                new() { ResourceId = resourceId, ResourceCode = "R" + resourceId, FactoryCode = "F1", Capacity = 1m }
            },

            CalendarSlots = new List<ResourceCalendarSlot>
            {
                new() { ResourceId = resourceId, Start = Day, End = Day.AddDays(10), IsAvailable = true }
            },

            ExecutionConstraints = new List<ExecutionConstraint>(),
            MaterialConstraints = new List<MaterialAvailabilitySlice>(),

            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters
                {
                    SchedulingDirection = "FORWARD",
                    AllowMerge = false,
                    AllowSplit = false
                },
                BatchPolicies = TestBatchPolicy.Permissive(new[] { materialId }, deptId),
                SetupTransitionRules = new List<SetupTransitionRuleSnapshot>()
            }
        };
    }
}
