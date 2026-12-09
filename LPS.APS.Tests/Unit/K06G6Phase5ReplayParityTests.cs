using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;
using RoutingOperation = LPS.APS.Core.Entities.APS.RoutingOperation;
using OperationResourceEligibility = LPS.APS.Core.Entities.APS.OperationResourceEligibility;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **G6「P5 可独立重放且结果与连续运行一致」的最小证据**（0号位 v2.30 §G6）。
///
/// <para>做法：同一份 `DomainSolveRequest`，</para>
/// <list type="number">
///   <item>A ＝ 生产入口 `FiniteCapacitySolver.SolveAsync`（P1→P5 连续跑）；</item>
///   <item>B ＝ **从请求重建上下文**后按同一顺序跑 P1→P5（即重放侧做的事：重建 constraints、
///         用同一批任务进 P5）。</item>
/// </list>
/// <para>要求两者业务结果**逐项相同**：Task 身份/时间多重集、份额合计、未排键与量。</para>
///
/// <para><b>本用例不证明</b>：跨进程/落盘 JSON 往返后的重放一致（那需要快照文件往返，另测）。</para>
/// </summary>
public sealed class K06G6Phase5ReplayParityTests
{
    private static readonly DateTime D0 = new(2026, 12, 28, 8, 0, 0);
    private const int DeptId = 100;
    private const string Stage = "STAGE1";
    private const string OpCode = "OP10";
    private const int ChildMaterial = 971;
    private const int ParentMaterial = 972;
    private const int ChildResource = 1;
    private const int ParentResource = 2;

    [Fact]
    public async Task 同一请求_重建上下文重跑_与连续运行结果逐项一致()
    {
        var requestA = Build();
        var requestB = Build();

        var a = await new FiniteCapacitySolver().SolveAsync(requestA);
        Assert.True(a.Success, a.ErrorMessage);

        // ── B：重放侧路径（重建 constraints → P2 → P3 → P4 → P5，与 SolveCoreAsync 同序）──
        var constraints = new PhaseOneConstraintBuilder().BuildConstraints(requestB);
        var initial = new PhaseTwoInitialScheduler().Schedule(requestB, constraints, CancellationToken.None);
        var diagnostics = new PhaseThreeDiagnostics().Diagnose(requestB, initial, constraints);
        var repair = new PhaseFourLocalRepair().Repair(requestB, initial, diagnostics, constraints, CancellationToken.None);
        var b = new PhaseFiveCompression().Compress(requestB, initial, repair, diagnostics, constraints, CancellationToken.None);

        Assert.True(b.Success, b.ErrorMessage);

        Assert.Equal(Signature(a), Signature(b));
        Assert.Equal(a.UnscheduledTasks.Select(u => u.DraftId).OrderBy(x => x, StringComparer.Ordinal),
                     b.UnscheduledTasks.Select(u => u.DraftId).OrderBy(x => x, StringComparer.Ordinal));
        Assert.Equal(a.UnscheduledTasks.Sum(u => u.UnscheduledQty), b.UnscheduledTasks.Sum(u => u.UnscheduledQty));
    }

    // ─────────────────────────────────────────────────────────────────────
    //  反证：只靠「request + P5 入口任务」重建上下文，不足以重放 P5
    //  （与生产 `APS_PHASE5_SNAPSHOT_DIR` / 离线探针同一条路）
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>
    /// **反证：只靠 `request` + P5 入口任务不足以重放 P5**（0号位 v2.30 §G6「输入状态完整」）。
    ///
    /// <para>实测：同一请求、同一批 P5 入口任务，只把 `ConstraintContext` 从 request 重建，
    /// 再调 <see cref="PhaseFiveCompression.Compress"/>，必报
    /// `TaskShare数量不闭合: ΣShare=50 超过 Quantity=12` —— P2/P4 留在 `ConstraintContext`
    /// 里的批方案/份额上下文没有被重建。落盘往返（request/tasks JSON）后同样如此，
    /// 说明不是序列化问题，而是**上下文缺失**。</para>
    ///
    /// <para>结论：`Phase5OnlyReplayProbeTest` 走的就是这条路，它报出的硬失败**不可信**；
    /// 真正的 P5 重放必须把 P2/P4 上下文一并快照（G6 待补）。在此之前只能保全诊断，
    /// 不得声称「可离线重放」。</para>
    ///
    /// <para>若本用例变红（重放成功），说明上下文快照已补齐 —— 届时改成正例逐步比对。</para>
    /// </summary>
    [Fact]
    public void 只重建上下文喂P5入口任务_会假报份额不闭合_证明该重放路径不可信()
    {
        var request = Build();
        var constraints = new PhaseOneConstraintBuilder().BuildConstraints(request);
        var initial = new PhaseTwoInitialScheduler().Schedule(request, constraints, CancellationToken.None);
        var diagnostics = new PhaseThreeDiagnostics().Diagnose(request, initial, constraints);
        var repair = new PhaseFourLocalRepair().Repair(request, initial, diagnostics, constraints, CancellationToken.None);
        var continuous = new PhaseFiveCompression().Compress(request, initial, repair, diagnostics, constraints);
        Assert.True(continuous.Success, continuous.ErrorMessage);

        var p5Entry = initial.ScheduledTasks.Concat(repair.RepairedTasks).ToList();
        Assert.NotEmpty(p5Entry);

        // ── ① 内存重放：只重建 constraints、只跑 P5（与 Phase5OnlyReplayProbeTest 同一路径）──
        var replayConstraints = new PhaseOneConstraintBuilder().BuildConstraints(Build());
        var replaySchedule = new InitialScheduleResult();
        replaySchedule.ScheduledTasks.AddRange(p5Entry);
        var replay = new PhaseFiveCompression()
            .Compress(Build(), replaySchedule, new RepairResult(), new DiagnosticsResult(), replayConstraints);

        Assert.False(replay.Success,
            "若重放成功，说明 P2/P4 上下文快照已补齐，应把本用例改成正例比对");
        Assert.Contains("TaskShare数量不闭合", replay.ErrorMessage);

        // ── ② 落盘往返：request/tasks 写盘再读回，结论必须与内存重放一致（同样失败）──
        var dir = Path.Combine(Path.GetTempPath(), "aps_p5_roundtrip_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var options = new JsonSerializerOptions
            {
                NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals,
                PropertyNameCaseInsensitive = true
            };
            var requestPath = Path.Combine(dir, "request.json");
            var tasksPath = Path.Combine(dir, "tasks.json");
            File.WriteAllBytes(requestPath, JsonSerializer.SerializeToUtf8Bytes(request, options));
            File.WriteAllBytes(tasksPath, JsonSerializer.SerializeToUtf8Bytes(p5Entry, options));

            var requestB = JsonSerializer.Deserialize<DomainSolveRequest>(File.ReadAllBytes(requestPath), options)!;
            var tasksB = JsonSerializer.Deserialize<List<FinalTaskDraft>>(File.ReadAllBytes(tasksPath), options)!;
            Assert.Equal(p5Entry.Count, tasksB.Count);

            var constraintsB = new PhaseOneConstraintBuilder().BuildConstraints(requestB);
            var scheduleB = new InitialScheduleResult();
            scheduleB.ScheduledTasks.AddRange(tasksB);
            var fromFile = new PhaseFiveCompression()
                .Compress(requestB, scheduleB, new RepairResult(), new DiagnosticsResult(), constraintsB);

            Assert.False(fromFile.Success);
            Assert.Contains("TaskShare数量不闭合", fromFile.ErrorMessage);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* 清理失败不影响结论 */ }
        }
    }

    /// <summary>业务签名：与 FinalDraftId（每次生成的 Guid）无关，只含身份/数量/时间。</summary>
    private static string Signature(DomainSolveResult r)
        => string.Join("\n", r.FinalTasks
            .Select(t => $"{t.SourceDraftId}|{t.MaterialId}|{t.StageCode}|{t.OperationCode}|"
                         + $"{t.Quantity:G29}|{t.PlannedStartTime:O}|{t.PlannedEndTime:O}|{t.ResourceId}")
            .OrderBy(x => x, StringComparer.Ordinal))
           + $"\nSHARE={r.AllocationShares.Sum(s => s.ComponentQty):G29}"
           + $"\nTASKS={r.FinalTasks.Count}";

    // ── 夹具（与 K06NonContiguousBatchSolveAsyncTests 同形：13/13/12/12 场景）──

    private static DomainSolveRequest Build() => new()
    {
        PlanVersionId = 1,
        DomainKey = "DOMAIN",
        PlanningStart = D0,
        PlanningEnd = D0.AddDays(30),
        LogicalProductionDemands = new List<LogicalProductionDemand>
        {
            Demand("C", ChildMaterial, allocSeq: 1, qty: 25m, seq: 1),
            Demand("P", ParentMaterial, allocSeq: 2, qty: 50m, seq: 2)
        },
        MaterialRequirementLinks = new List<MaterialRequirementLink>
        {
            new()
            {
                ConsumerLogicalDemandKey = "P", ProducerLogicalDemandKey = "C", ChildDemandKey = "C",
                ConsumerMaterialId = ParentMaterial, ProducerMaterialId = ChildMaterial,
                RequiredQty = 100m, ProducerAllocationSequence = 1L, LagMinutes = 0m
            }
        },
        RoutingOperations = new List<RoutingOperation> { Op(ChildMaterial), Op(ParentMaterial) },
        OperationResourceEligibility = new List<OperationResourceEligibility>
        {
            Elig(ChildMaterial, ChildResource), Elig(ParentMaterial, ParentResource)
        },
        MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
        {
            new() { MaterialId = ChildMaterial, StageCode = Stage, ProductionDepartmentId = DeptId },
            new() { MaterialId = ParentMaterial, StageCode = Stage, ProductionDepartmentId = DeptId }
        },
        Resources = new List<ResourceDefinition>
        {
            new() { ResourceId = ChildResource, ResourceCode = "RC", FactoryCode = "F1", Capacity = 1m },
            new() { ResourceId = ParentResource, ResourceCode = "RP", FactoryCode = "F1", Capacity = 1m }
        },
        CalendarSlots = new List<ResourceCalendarSlot>
        {
            new() { ResourceId = ChildResource, Start = D0, End = D0.AddHours(2), IsAvailable = true },
            new() { ResourceId = ParentResource, Start = D0, End = D0.AddHours(8), IsAvailable = true }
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
                SchedulingDirection = "FORWARD",
                AllowMerge = false,
                AllowSplit = true
            },
            BatchPolicies = new[]
            {
                new BatchPolicyRuleSnapshot
                {
                    MaterialId = ChildMaterial, ProductionDepartmentId = DeptId,
                    MinExecutionBatchQty = 25m, MaxExecutionBatchQty = 25m,
                    AllowSplit = false, AllowMerge = false
                },
                new BatchPolicyRuleSnapshot
                {
                    MaterialId = ParentMaterial, ProductionDepartmentId = DeptId,
                    MinExecutionBatchQty = 20m, MaxExecutionBatchQty = 20m,
                    AllowSplit = true, AllowMerge = false
                }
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
            RequiredAvailableTime = D0.AddDays(30),
            DemandSequence = seq,
            QuantityAuthority = QuantityAuthorityValues.None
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
