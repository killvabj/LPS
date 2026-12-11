using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;
using Xunit.Abstractions;
using RoutingOperation = LPS.APS.Core.Entities.APS.RoutingOperation;
using OperationResourceEligibility = LPS.APS.Core.Entities.APS.OperationResourceEligibility;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **G6 真重放**：Phase5 入口快照三件（`request.json` / `tasks.json` / **`context.json`**）
/// → 读回 → 重建上下文并灌回六张运行期表 → **单独跑 P5** → 与连续运行签名一致。
///
/// <para>为什么之前失败：`Phase5OnlyReplayProbeTest` 只读 request+tasks，漏了 `context.json`；
/// r14921 的手工补表也只补了 7 张里的 3 张。本用例走**生产同一份**
/// `SnapshotPhase5Inputs` 写、`ApplyContextSnapshotForTest` 读。</para>
/// </summary>
public sealed class K06G6Phase5ReplayFromContextTests
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    private static readonly DateTime D0 = new(2026, 12, 21, 8, 0, 0);
    private const int DeptId = 941;
    private const string Stage = "S1";
    private const int ParentMaterial = 100;
    private const int ChildMaterial = 200;

    private readonly ITestOutputHelper _output;

    public K06G6Phase5ReplayFromContextTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void 带context快照_读回重建_单独跑P5_与连续运行一致()
    {
        var request = Build();
        var constraints = new PhaseOneConstraintBuilder().BuildConstraints(request);
        var initial = new PhaseTwoInitialScheduler().Schedule(request, constraints, CancellationToken.None);
        var diagnostics = new PhaseThreeDiagnostics().Diagnose(request, initial, constraints);
        var repair = new PhaseFourLocalRepair().Repair(request, initial, diagnostics, constraints, CancellationToken.None);
        var p5Entry = initial.ScheduledTasks.Concat(repair.RepairedTasks).ToList();
        Assert.NotEmpty(p5Entry);

        var dir = Path.Combine(Path.GetTempPath(), "aps_p5_ctx_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // 0号位 v2.32：**P5 入口先存后跑** —— 快照在任何 P5 调用之前取，
            // 不依赖「P5 不会修改被取对象」这一假设。
            PhaseFiveCompression.SnapshotPhase5InputsForTest(dir, p5Entry, request, constraints, initial, repair);
            Assert.True(File.Exists(Path.Combine(dir, "context.json")), "context.json 未生成");

            var continuous = new PhaseFiveCompression().Compress(request, initial, repair, diagnostics, constraints);
            Assert.True(continuous.Success, continuous.ErrorMessage);

            var requestB = JsonSerializer.Deserialize<DomainSolveRequest>(
                File.ReadAllBytes(Path.Combine(dir, "request.json")), Options)!;
            var tasksB = JsonSerializer.Deserialize<List<FinalTaskDraft>>(
                File.ReadAllBytes(Path.Combine(dir, "tasks.json")), Options)!;
            var contextB = new PhaseOneConstraintBuilder().BuildConstraints(requestB);
            PhaseFiveCompression.ApplyContextSnapshotForTest(
                contextB, PhaseFiveCompression.LoadContextSnapshot(dir));

            var scheduleB = new InitialScheduleResult();
            scheduleB.ScheduledTasks.AddRange(tasksB);
            PhaseFiveCompression.ApplyResultSnapshotForTest(
                scheduleB, PhaseFiveCompression.LoadContextSnapshot(dir));

            var replay = new PhaseFiveCompression()
                .Compress(requestB, scheduleB, new RepairResult(), new DiagnosticsResult(), contextB);

            _output.WriteLine($"连续: Tasks={continuous.FinalTasks.Count} U={continuous.UnscheduledTasks.Sum(u => u.UnscheduledQty):G29}");
            _output.WriteLine($"重放: Tasks={replay.FinalTasks.Count} U={replay.UnscheduledTasks.Sum(u => u.UnscheduledQty):G29}");

            Assert.True(replay.Success, replay.ErrorMessage);

            // 0号位 v2.32：不能只比 Task 签名/份额总量/任务数 —— 逐键 U、四账、资源占用、份额都逐值比。
            Assert.Equal(Signature(continuous), Signature(replay));
            Assert.Equal(UnscheduledSignature(continuous), UnscheduledSignature(replay));
            Assert.Equal(LedgerSignature(constraints), LedgerSignature(contextB));
            Assert.Equal(OccupancySignature(continuous.FinalTasks), OccupancySignature(replay.FinalTasks));
            Assert.Equal(ShareSignature(continuous), ShareSignature(replay));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    /// <summary>逐键未排量排序串（键 + 量 + 原因）。</summary>
    private static string UnscheduledSignature(DomainSolveResult r)
        => string.Join("|", r.UnscheduledTasks
            .Select(u => $"{u.DraftId}|{u.UnscheduledQty:G29}|{u.Reason}")
            .OrderBy(x => x, StringComparer.Ordinal));

    /// <summary>四本账逐键排序串。</summary>
    private static string LedgerSignature(ConstraintContext c)
    {
        static string Dump<TKey>(IEnumerable<KeyValuePair<TKey, decimal>> src)
            => string.Join(";", src.OrderBy(kv => kv.Key!.ToString(), StringComparer.Ordinal)
                .Select(kv => $"{kv.Key}={kv.Value:G29}"));

        return "EDGE[" + Dump(c.SharedSupplyCommittedByEdge) + "]"
             + "QTY[" + Dump(c.SharedSupplyConsumedQty) + "]"
             + "SRC[" + Dump(c.SharedSupplyConsumedBySource) + "]"
             + "PARENT[" + Dump(c.SharedSupplyCommittedByParentSource) + "]";
    }

    /// <summary>资源占用串（资源 → 任务起止排序）。</summary>
    private static string OccupancySignature(IReadOnlyList<FinalTaskDraft> tasks)
        => string.Join("|", tasks.Where(t => t.ResourceId.HasValue)
            .GroupBy(t => t.ResourceId!.Value)
            .OrderBy(g => g.Key)
            .Select(g => g.Key + ":" + string.Join(",", g
                .OrderBy(t => t.PlannedStartTime)
                .Select(t => $"{t.SourceDraftId}|{t.OperationCode}|{t.PlannedStartTime:O}-{t.PlannedEndTime:O}"))));

    /// <summary>逐任务份额串。</summary>
    private static string ShareSignature(DomainSolveResult r)
        => string.Join("|", r.AllocationShares
            .Select(s => $"{s.FinalDraftId}|{s.ComponentQty:G29}")
            .OrderBy(x => x, StringComparer.Ordinal));

    private static string Signature(DomainSolveResult r)
        => string.Join("\n", r.FinalTasks
            .Select(t => $"{t.SourceDraftId}|{t.StageCode}|{t.OperationCode}|{t.Quantity:G29}|"
                         + $"{t.PlannedStartTime:O}|{t.PlannedEndTime:O}|{t.ResourceId}")
            .OrderBy(x => x, StringComparer.Ordinal))
           + $"\nSHARE={r.AllocationShares.Sum(s => s.ComponentQty):G29}"
           + $"\nTASKS={r.FinalTasks.Count}";

    private static DomainSolveRequest Build() => new()
    {
        PlanVersionId = 1,
        DomainKey = "DOMAIN",
        PlanningStart = D0,
        PlanningEnd = D0.AddDays(30),
        LogicalProductionDemands = new List<LogicalProductionDemand>
        {
            Demand("C", ChildMaterial, 1),
            Demand("P", ParentMaterial, 2)
        },
        MaterialRequirementLinks = new List<MaterialRequirementLink>
        {
            new()
            {
                ConsumerLogicalDemandKey = "P", ProducerLogicalDemandKey = "C", ChildDemandKey = "C",
                ConsumerMaterialId = ParentMaterial, ProducerMaterialId = ChildMaterial,
                RequiredQty = 10m, ProducerAllocationSequence = 1, LagMinutes = 0m
            }
        },
        RoutingOperations = new List<RoutingOperation>
        {
            Op(ChildMaterial, "C10"), Op(ParentMaterial, "P10")
        },
        OperationResourceEligibility = new List<OperationResourceEligibility>
        {
            Elig(ChildMaterial, "C10", 9002), Elig(ParentMaterial, "P10", 9001)
        },
        MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
        {
            new() { MaterialId = ChildMaterial, StageCode = Stage, ProductionDepartmentId = DeptId },
            new() { MaterialId = ParentMaterial, StageCode = Stage, ProductionDepartmentId = DeptId }
        },
        Resources = new List<ResourceDefinition>
        {
            new() { ResourceId = 9002, ResourceCode = "RC", FactoryCode = "F1", Capacity = 1m },
            new() { ResourceId = 9001, ResourceCode = "RP", FactoryCode = "F1", Capacity = 1m }
        },
        CalendarSlots = new List<ResourceCalendarSlot>
        {
            new() { ResourceId = 9002, Start = D0, End = D0.AddDays(30), IsAvailable = true },
            new() { ResourceId = 9001, Start = D0, End = D0.AddDays(30), IsAvailable = true }
        },
        MaterialConstraints = new List<MaterialAvailabilitySlice>
        {
            new() { AllocationSequence = 1, MaterialId = ChildMaterial, FactoryId = 1, Quantity = 1000m, AvailableTime = D0 },
            new() { AllocationSequence = 2, MaterialId = ParentMaterial, FactoryId = 1, Quantity = 1000m, AvailableTime = D0 }
        },
        StrategySnapshot = new SolverStrategySnapshot
        {
            Parameters = new FiniteCapacityParameters
            {
                SchedulingDirection = "FORWARD", AllowMerge = false, AllowSplit = false
            },
            BatchPolicies = new[]
            {
                new BatchPolicyRuleSnapshot
                {
                    MaterialId = ChildMaterial, ProductionDepartmentId = DeptId,
                    MinExecutionBatchQty = 10m, MaxExecutionBatchQty = 10m,
                    AllowSplit = false, AllowMerge = false
                },
                new BatchPolicyRuleSnapshot
                {
                    MaterialId = ParentMaterial, ProductionDepartmentId = DeptId,
                    MinExecutionBatchQty = 10m, MaxExecutionBatchQty = 10m,
                    AllowSplit = false, AllowMerge = false
                }
            }
        }
    };

    private static LogicalProductionDemand Demand(string key, int materialId, int seq) => new()
    {
        LogicalDemandKey = key,
        DemandKey = "ORDER_" + key,
        AllocationSequence = seq,
        MaterialId = materialId,
        FactoryId = 1,
        IsRootDemand = true,
        StartStageCode = Stage,
        NetOutputQty = 10m,
        PlannedProcessQty = 10m,
        UOM = "PS",
        DemandSequence = seq,
        RequiredAvailableTime = D0.AddDays(20),
        QuantityAuthority = QuantityAuthorityValues.None
    };

    private static RoutingOperation Op(int materialId, string op) => new()
    {
        MaterialId = materialId, ProductionDepartmentId = DeptId, RouteCode = "R1", PathId = 1,
        OperationCode = op, OperationName = op, StageCode = Stage, StandardDuration = 60m, SetupTime = 0m
    };

    private static OperationResourceEligibility Elig(int materialId, string op, int resourceId) => new()
    {
        MaterialId = materialId, ProductionDepartmentId = DeptId, RouteCode = "R1",
        OperationCode = op, ResourceId = resourceId, Priority = 1, CapacityFactor = 1m
    };
}
