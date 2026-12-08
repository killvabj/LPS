using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;
using Xunit.Abstractions;
using RoutingOperation = LPS.APS.Core.Entities.APS.RoutingOperation;
using OperationResourceEligibility = LPS.APS.Core.Entities.APS.OperationResourceEligibility;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **K07：同输入 Off / Both 小型对照**（0号位 v2.17 §1「同输入Off/Both做小型对照，
/// 给实际调用路径及耗时/候选数即可；41.9ms 仅为小基准，不证明生产替换性能」）。
///
/// <para>断言口径：</para>
/// <list type="number">
///   <item><b>业务结果等价</b>：同一夹具下 Off 与 Both 产出的 Task 键集逐值相同（路径切换不改业务）；</item>
///   <item><b>路径确实被切</b>：Both 必须出现 `K07_SLOT_ADAPTER` 自报且计数 &gt; 0（否则没验到任何东西）；</item>
///   <item><b>耗时只打印不断言</b>（机器波动不造假红），供回执引用。</item>
/// </list>
/// <para>纯内存、合成夹具，不连库。</para>
/// </summary>
public class K07OffBothComparisonTests
{
    private readonly ITestOutputHelper _output;

    public K07OffBothComparisonTests(ITestOutputHelper output) => _output = output;

    private static readonly DateTime D0 = new(2026, 12, 15, 8, 0, 0);
    private static readonly DateTime D1 = new(2026, 12, 30, 0, 0, 0);
    private const int DeptId = 100;
    private const int ResourceId = 1;
    private const string Stage = "STAGE1";
    private const string OpCode = "OP10";

    [Fact]
    public async Task 同输入_Off与Both业务等价_且Both确实走新路径()
    {
        // 预热：首次调用含 JIT/静态初始化，两侧都先跑一遍再计时。
        await new FiniteCapacitySolver { K07AdapterModeOverride = K07AdapterMode.Off }.SolveAsync(Build());
        await new FiniteCapacitySolver { K07AdapterModeOverride = K07AdapterMode.Both }.SolveAsync(Build());

        var offSolver = new FiniteCapacitySolver { K07AdapterModeOverride = K07AdapterMode.Off };
        var swOff = Stopwatch.StartNew();
        var off = await offSolver.SolveAsync(Build());
        swOff.Stop();

        var bothSolver = new FiniteCapacitySolver { K07AdapterModeOverride = K07AdapterMode.Both };
        var swBoth = Stopwatch.StartNew();
        var both = await bothSolver.SolveAsync(Build());
        swBoth.Stop();

        Assert.True(off.Success, off.ErrorMessage);
        Assert.True(both.Success, both.ErrorMessage);

        // ① 业务结果等价（同一夹具、同一输入；路径切换不得改变任务）
        Assert.Equal(TaskKeys(off), TaskKeys(both));

        // ② Both 确实切到达适配器（自报计数非 0）
        var note = both.SolveTraceNotes.FirstOrDefault(n => n.ReasonCode == "K07_SLOT_ADAPTER");
        Assert.NotNull(note);
        var forwardCalls = ParseCount(note!.Message, "P2 产品身份找槽 ", " 次");
        var backwardCalls = ParseCount(note.Message, "倒排 ", " 次");
        Assert.True(forwardCalls > 0 || backwardCalls > 0,
            $"Both 下适配器计数为 0，等于没切路径：{note.Message}");

        // ③ Off 不得出现该自报（默认关闭零额外开销）
        Assert.DoesNotContain(off.SolveTraceNotes, n => n.ReasonCode == "K07_SLOT_ADAPTER");

        _output.WriteLine($"K07 Off/Both 对照（本机，同输入同构建）："
            + $"Off={swOff.Elapsed.TotalMilliseconds:F1}ms / Both={swBoth.Elapsed.TotalMilliseconds:F1}ms；"
            + $"任务数={off.FinalTasks.Count}；调用路径计数：P2 产品身份找槽={forwardCalls}、倒排={backwardCalls}；"
            + $"自报原文：{note.Message}");
    }

    // ── 倒排/MIXED：给定倒排窗被占 ⇒ Both 走原语往前找合法槽，且结果不与占用重叠 ──
    [Fact]
    public async Task 倒排_给定窗被占_Both由原语前移_且不与占用重叠()
    {
        var both = await new FiniteCapacitySolver { K07AdapterModeOverride = K07AdapterMode.Both }
            .SolveAsync(BuildBackwardOccupied());

        Assert.True(both.Success, both.ErrorMessage);

        var note = both.SolveTraceNotes.FirstOrDefault(n => n.ReasonCode == "K07_SLOT_ADAPTER");
        Assert.NotNull(note);
        var backwardCalls = ParseCount(note!.Message, "倒排 ", " 次");
        Assert.True(backwardCalls > 0, $"倒排入口未被调用：{note.Message}");

        // 被排的 d1 不得与锁定块 [11:00,12:00) 重叠。
        var d1 = Assert.Single(both.FinalTasks.Where(t => t.SourceDraftId == "d1"));
        Assert.False(d1.PlannedStartTime < D0.AddHours(12) && D0.AddHours(11) < d1.PlannedEndTime,
            $"d1 [{d1.PlannedStartTime:O},{d1.PlannedEndTime:O}) 与锁定块 11:00-12:00 重叠");

        _output.WriteLine($"倒排前移：d1=[{d1.PlannedStartTime:HH:mm},{d1.PlannedEndTime:HH:mm})，"
            + $"倒排调用={backwardCalls}；自报={note.Message}");
    }

    // ── MIXED：先倒排、失败转正排；Both 下必须真实调用倒排入口，且终态不得与锁定重叠 ──
    [Fact]
    public async Task MIXED模式_倒排真实调用_且终态合法()
    {
        var both = await new FiniteCapacitySolver { K07AdapterModeOverride = K07AdapterMode.Both }
            .SolveAsync(BuildBackwardOccupied("MIXED"));

        Assert.True(both.Success, both.ErrorMessage);

        var note = both.SolveTraceNotes.FirstOrDefault(n => n.ReasonCode == "K07_SLOT_ADAPTER");
        Assert.NotNull(note);
        var backwardCalls = ParseCount(note!.Message, "倒排 ", " 次");
        Assert.True(backwardCalls > 0, $"MIXED 下倒排入口未被调用：{note.Message}");

        // d1 若落定，不得与锁定块 [11:00,12:00) 重叠。
        var d1 = both.FinalTasks.FirstOrDefault(t => t.SourceDraftId == "d1");
        if (d1 is not null)
        {
            Assert.False(d1.PlannedStartTime < D0.AddHours(12) && D0.AddHours(11) < d1.PlannedEndTime,
                $"d1 [{d1.PlannedStartTime:O},{d1.PlannedEndTime:O}) 与锁定块 11:00-12:00 重叠");
        }

        _output.WriteLine($"MIXED：倒排调用={backwardCalls}；d1={d1?.PlannedStartTime:HH:mm}-{d1?.PlannedEndTime:HH:mm}；自报={note.Message}");
    }

    // ── 倒排负例：下界之内没有任何够长的空档 ⇒ 不得放行，必须保持未排并给可读原因 ──
    [Fact]
    public async Task 倒排负例_下界内无空档_不得放行()
    {
        var both = await new FiniteCapacitySolver { K07AdapterModeOverride = K07AdapterMode.Both }
            .SolveAsync(BuildBackwardFullyOccupied());

        Assert.True(both.Success, both.ErrorMessage);
        var d1Task = both.FinalTasks.FirstOrDefault(t => t.SourceDraftId == "d1");
        Assert.True(d1Task is null,
            "d1 被放进已占满的窗口：" + string.Join("; ", both.FinalTasks.Select(
                t => $"{t.SourceDraftId}[{t.PlannedStartTime:HH:mm},{t.PlannedEndTime:HH:mm})")));

        var unscheduled = both.UnscheduledTasks.FirstOrDefault(u => u.DraftId == "d1");
        Assert.NotNull(unscheduled);
        Assert.False(string.IsNullOrWhiteSpace(unscheduled!.Reason), "未排必须给可读原因");
    }

    /// <summary>整段 08:00–12:00 被锁定块占满 ⇒ 倒排与正排都没有空档（不是「没找到」，是真没有）。</summary>
    private static DomainSolveRequest BuildBackwardFullyOccupied()
    {
        var req = BuildBackwardOccupied();
        return new DomainSolveRequest
        {
            PlanVersionId = req.PlanVersionId,
            DomainKey = req.DomainKey,
            PlanningStart = req.PlanningStart,
            PlanningEnd = req.PlanningEnd,
            LogicalProductionDemands = req.LogicalProductionDemands,
            RoutingOperations = req.RoutingOperations,
            OperationResourceEligibility = req.OperationResourceEligibility,
            MaterialStageDepartmentContexts = req.MaterialStageDepartmentContexts,
            Resources = req.Resources,
            CalendarSlots = req.CalendarSlots,
            ExecutionConstraints = new List<ExecutionConstraint>
            {
                new()
                {
                    DraftId = "dL",
                    ResourceId = ResourceId,
                    LockedStart = D0,
                    LockedEnd = D0.AddHours(8),   // 08:00–16:00 全占（与日历同长）
                    ConstraintType = "DISPATCHED_IMMOVABLE",
                    StageCode = Stage,
                    OperationCode = OpCode,
                    LockedQuantity = 1m,
                    LockedNetOutputQty = 1m,
                    LockedPlannedProcessQty = 1m
                }
            },
            MaterialConstraints = req.MaterialConstraints,
            StrategySnapshot = req.StrategySnapshot
        };
    }

    /// <summary>
    /// BACKWARD：d1 交期 12:00、时长 60min ⇒ 给定倒排窗 [11:00,12:00) 被 dL 锁定块占住。
    /// 旧判据（窗被占即 null）会失败；Both 下由原语往前找合法槽。
    /// </summary>
    private static DomainSolveRequest BuildBackwardOccupied(string direction = "BACKWARD")
    {
        var baseReq = Build();
        return new DomainSolveRequest
        {
            PlanVersionId = baseReq.PlanVersionId,
            DomainKey = baseReq.DomainKey,
            PlanningStart = D0,
            PlanningEnd = D1,
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                Demand("d1", 1, 1),
                Demand("dL", 1, 2)
            },
            RoutingOperations = baseReq.RoutingOperations,
            OperationResourceEligibility = baseReq.OperationResourceEligibility,
            MaterialStageDepartmentContexts = baseReq.MaterialStageDepartmentContexts,
            Resources = baseReq.Resources,
            CalendarSlots = new List<ResourceCalendarSlot>
            {
                new() { ResourceId = ResourceId, Start = D0, End = D0.AddHours(8), IsAvailable = true }
            },
            ExecutionConstraints = new List<ExecutionConstraint>
            {
                new()
                {
                    DraftId = "dL",
                    ResourceId = ResourceId,
                    LockedStart = D0.AddHours(3),   // 11:00
                    LockedEnd = D0.AddHours(4),     // 12:00
                    ConstraintType = "DISPATCHED_IMMOVABLE",
                    StageCode = Stage,
                    OperationCode = OpCode,
                    LockedQuantity = 1m,
                    LockedNetOutputQty = 1m,
                    LockedPlannedProcessQty = 1m
                }
            },
            MaterialConstraints = new List<MaterialAvailabilitySlice>
            {
                new() { AllocationSequence = 1, MaterialId = 1, FactoryId = 1, Quantity = 1000m, AvailableTime = D0 },
                new() { AllocationSequence = 2, MaterialId = 1, FactoryId = 1, Quantity = 1000m, AvailableTime = D0 }
            },
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters { SchedulingDirection = direction },
                BatchPolicies = TestBatchPolicy.Permissive(new[] { 1 }, DeptId)
            }
        };
    }

    private static string[] TaskKeys(DomainSolveResult r) => r.FinalTasks
        .Select(t => $"{t.SourceDraftId}|{t.ResourceId}|{t.PlannedStartTime:O}|{t.PlannedEndTime:O}|{t.Quantity}")
        .OrderBy(k => k, StringComparer.Ordinal)
        .ToArray();

    private static int ParseCount(string text, string prefix, string suffix)
    {
        var i = text.IndexOf(prefix, StringComparison.Ordinal);
        if (i < 0) return 0;
        i += prefix.Length;
        var j = text.IndexOf(suffix, i, StringComparison.Ordinal);
        if (j < 0) return 0;
        return int.TryParse(text[i..j], out var v) ? v : 0;
    }

    private static DomainSolveRequest Build()
    {
        var demands = new[]
        {
            Demand("d1", materialId: 1, seq: 1),
            Demand("d2", materialId: 1, seq: 2)
        };

        return new DomainSolveRequest
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = D0,
            PlanningEnd = D1,
            LogicalProductionDemands = demands.ToList(),
            RoutingOperations = new List<RoutingOperation>
            {
                new()
                {
                    MaterialId = 1, ProductionDepartmentId = DeptId, RouteCode = "DEFAULT", PathId = 1,
                    OperationCode = OpCode, StageCode = Stage, StandardDuration = 3600m, SetupTime = 0m
                }
            },
            OperationResourceEligibility = new List<OperationResourceEligibility>
            {
                new()
                {
                    MaterialId = 1, ProductionDepartmentId = DeptId, RouteCode = "DEFAULT",
                    OperationCode = OpCode, ResourceId = ResourceId, Priority = 1, CapacityFactor = 1m
                }
            },
            MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = 1, StageCode = Stage, ProductionDepartmentId = DeptId }
            },
            Resources = new List<ResourceDefinition>
            {
                new() { ResourceId = ResourceId, ResourceCode = "R1", FactoryCode = "F1", Capacity = 1m }
            },
            CalendarSlots = new List<ResourceCalendarSlot>
            {
                new() { ResourceId = ResourceId, Start = D0, End = D0.AddHours(8), IsAvailable = true }
            },
            MaterialConstraints = new List<MaterialAvailabilitySlice>
            {
                new() { AllocationSequence = 1, MaterialId = 1, FactoryId = 1, Quantity = 1000m, AvailableTime = D0 }
            },
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters { SchedulingDirection = "FORWARD" },
                BatchPolicies = TestBatchPolicy.Permissive(new[] { 1 }, DeptId)
            }
        };
    }

    private static LogicalProductionDemand Demand(string key, int materialId, int seq)
        => new()
        {
            LogicalDemandKey = key,
            PlanVersionId = 1L,
            DomainKey = "DOMAIN",
            AllocationSequence = seq,
            DemandKey = key,
            MaterialId = materialId,
            FactoryId = 1,
            StartStageCode = Stage,
            NetOutputQty = 1m,
            PlannedProcessQty = 1m,
            RequiredAvailableTime = D1,
            DemandSequence = seq
        };
}
