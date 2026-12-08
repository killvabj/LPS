using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using LPS.APS.Shared.Models;
using Xunit;
using RoutingOperation = LPS.APS.Core.Entities.APS.RoutingOperation;
using OperationResourceEligibility = LPS.APS.Core.Entities.APS.OperationResourceEligibility;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **K07 生产候选适配器：真实 <c>SolveAsync</c> 启用验证**（0号位 执行函 v2.8 §2.2）。
///
/// <para>验的不是 helper，而是把 P2 正排/倒排入口**真的切到统一原语**后，跑完整
/// <c>FiniteCapacitySolver.SolveAsync</c>：</para>
/// <list type="number">
///   <item>选择：产出的任务槽与独立几何复核一致（落在单一日历窗内、不与既有占用重叠）；</item>
///   <item>写入：多条需求顺序排下时，占用真的被追加（第二条不得与第一条重叠）；</item>
///   <item>失败回滚：无槽需求不得留下任何占用残留（后续需求仍能拿到最早起点）；</item>
///   <item>默认关闭：不产 <c>K07_SLOT_ADAPTER</c> 诊断，行为与旧路径逐字相同。</item>
/// </list>
///
/// <para>纯内存、合成夹具，不连库、不长跑。v2.8 明确「仍不授权正式启用」⇒ 仅内部注入可开。</para>
/// </summary>
public class K07AdapterSolveTests
{
    private static readonly DateTime D0 = new(2026, 9, 1, 8, 0, 0);
    private static readonly DateTime D1 = new(2026, 9, 30, 0, 0, 0);

    // ── ① 默认关闭：不发适配器诊断 ──
    [Fact]
    public async Task 适配器关闭_不产K07_ADAPTER诊断()
    {
        var result = await new FiniteCapacitySolver { K07AdapterModeOverride = K07AdapterMode.Off }
            .SolveAsync(BuildRequest(calHours: 8, demands: new[] { ("d1", 1m) }));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.DoesNotContain(result.SolveTraceNotes, n => n.ReasonCode == "K07_SLOT_ADAPTER");
    }

    // ── ② 正排：启用后与关闭产出相同任务，且槽可独立复核 ──
    [Fact]
    public async Task 正排适配器_与关闭产出相同任务_槽落在日历内且无重叠()
    {
        var baseline = await new FiniteCapacitySolver { K07AdapterModeOverride = K07AdapterMode.Off }
            .SolveAsync(BuildRequest(calHours: 8, demands: new[] { ("d1", 1m) }));
        var adapted = await new FiniteCapacitySolver { K07AdapterModeOverride = K07AdapterMode.Forward }
            .SolveAsync(BuildRequest(calHours: 8, demands: new[] { ("d1", 1m) }));

        Assert.True(baseline.Success, baseline.ErrorMessage);
        Assert.True(adapted.Success, adapted.ErrorMessage);

        Assert.Equal(TaskKeys(baseline), TaskKeys(adapted));

        var task = Assert.Single(adapted.FinalTasks);
        Assert.True(task.PlannedStartTime >= D0, $"起点 {task.PlannedStartTime:O} 早于日历起点");
        Assert.True(task.PlannedEndTime <= D0.AddHours(8), $"终点 {task.PlannedEndTime:O} 超出日历");
        Assert.True(task.PlannedStartTime <= task.PlannedEndTime);

        // 2026-12-04：P2 生产调用点已切到「带产品身份」的 `FindSlotWithAdapter`
        //   ⇒ 本路径不再经 `FindForwardSlot` 的旧比对计数（`正排 N 次`），改报产品身份找槽次数。
        var note = Assert.Single(adapted.SolveTraceNotes.Where(n => n.ReasonCode == "K07_SLOT_ADAPTER"));
        Assert.Equal("Info", note.Level);
        Assert.Contains("P2 产品身份找槽 1 次", note.Message);
        Assert.Contains("给槽 1", note.Message);
        Assert.Contains("未正式启用", note.Message);
    }

    // ── ③ 写入/占用：两条需求顺序排下，第二条不得与第一条重叠 ──
    [Fact]
    public async Task 正排适配器_两条需求顺序排下_占用被追加且不重叠()
    {
        var adapted = await new FiniteCapacitySolver { K07AdapterModeOverride = K07AdapterMode.Forward }
            .SolveAsync(BuildRequest(calHours: 8, demands: new[] { ("d1", 1m), ("d2", 1m) }));

        Assert.True(adapted.Success, adapted.ErrorMessage);
        Assert.Equal(2, adapted.FinalTasks.Count);

        var tasks = adapted.FinalTasks.OrderBy(t => t.PlannedStartTime).ToArray();
        Assert.True(tasks[0].PlannedEndTime <= tasks[1].PlannedStartTime,
            $"任务重叠：[{tasks[0].PlannedStartTime:O},{tasks[0].PlannedEndTime:O}] 与 "
            + $"[{tasks[1].PlannedStartTime:O},{tasks[1].PlannedEndTime:O}]");
        Assert.All(tasks, t => Assert.True(t.PlannedEndTime <= D0.AddHours(8)));
    }

    // ── ④ 失败回滚：无槽需求不留占用残留 ──
    [Fact]
    public async Task 正排适配器_无槽需求不回滚失败_后续需求仍拿最早起点()
    {
        // d1 需要 3600 分钟（60h）> 8h 日历 ⇒ 必然无槽；d2 只需 60 分钟。
        var adapted = await new FiniteCapacitySolver { K07AdapterModeOverride = K07AdapterMode.Forward }
            .SolveAsync(BuildRequest(
                calHours: 8,
                demands: new[] { ("d1", 60m), ("d2", 1m) },
                durationSeconds: 3600m));

        Assert.True(adapted.Success, adapted.ErrorMessage);

        var d2 = Assert.Single(adapted.FinalTasks.Where(t => t.SourceDraftId == "d2"));
        Assert.Equal(D0, d2.PlannedStartTime);           // 若失败请求泄漏占用，这里会被推后
        Assert.Equal(D0.AddMinutes(60), d2.PlannedEndTime);

        // 失败需求不得产出任务
        Assert.DoesNotContain(adapted.FinalTasks, t => t.SourceDraftId == "d1");
        var note = Assert.Single(adapted.SolveTraceNotes.Where(n => n.ReasonCode == "K07_SLOT_ADAPTER"));
        Assert.Contains("无槽(含两侧Setup不可证/未找到) 1", note.Message);
    }

    // ── ⑤ 倒排：启用 Both 后候选合法且与旧判据一致 ──
    [Fact]
    public async Task 倒排适配器_候选合法_与旧判据一致()
    {
        var baseline = await new FiniteCapacitySolver { K07AdapterModeOverride = K07AdapterMode.Off }
            .SolveAsync(BuildBackwardRequest(calHours: 16, qty: 1m));
        var adapted = await new FiniteCapacitySolver { K07AdapterModeOverride = K07AdapterMode.Both }
            .SolveAsync(BuildBackwardRequest(calHours: 16, qty: 1m));

        Assert.True(baseline.Success, baseline.ErrorMessage);
        Assert.True(adapted.Success, adapted.ErrorMessage);
        Assert.Equal(TaskKeys(baseline), TaskKeys(adapted));

        var note = adapted.SolveTraceNotes.FirstOrDefault(n => n.ReasonCode == "K07_SLOT_ADAPTER");
        Assert.NotNull(note);
        Assert.Contains("倒排", note!.Message);

        // 倒排入口确实被调用过：不是 0 次（否则这条用例什么都没验到）
        var backwardCalls = ParseCount(note.Message, "倒排 ", " 次");
        Assert.True(backwardCalls >= 1, $"倒排入口未被调用：{note.Message}");
        Assert.Contains("两侧非法 0", note.Message);
    }

    // ── ⑥ 正排单窗不足但累计够：P2 适配器报「无槽」；跨窗只由 Phase4 兜底，不在 P2 静默发生 ──
    [Fact]
    public async Task 正排适配器_单窗不足累计够_跨窗只在Phase4兜底()
    {
        // 两片各 4h、中间隔 12h；需求 6h ⇒ 单窗装不下、累计够。
        var adapted = await new FiniteCapacitySolver { K07AdapterModeOverride = K07AdapterMode.Forward }
            .SolveAsync(BuildTwoWindowRequest());

        Assert.True(adapted.Success, adapted.ErrorMessage);

        // ① P2 正排入口自己没给出槽（统一原语判「技术未求解」，不产跨窗候选）。
        var note = Assert.Single(adapted.SolveTraceNotes.Where(n => n.ReasonCode == "K07_SLOT_ADAPTER"));
        Assert.Contains("无槽(含两侧Setup不可证/未找到) 1", note.Message);

        // ② 最终任务若有，必是 Phase4 授权跨窗的结果：**没有任何单一日历窗装得下它**。
        //    若 P2 私自跨窗，它同样会不落在单窗内 —— 但 ① 已证 P2 报告无槽，
        //    两者同真即「跨窗发生在 P2 之后」。
        foreach (var t in adapted.FinalTasks)
        {
            var insideSingleWindow =
                (D0 <= t.PlannedStartTime && t.PlannedEndTime <= D0.AddHours(4))
                || (D0.AddHours(16) <= t.PlannedStartTime && t.PlannedEndTime <= D0.AddHours(20));
            Assert.False(insideSingleWindow,
                $"任务 [{t.PlannedStartTime:O},{t.PlannedEndTime:O}] 完整落在单一 4h 窗内，"
                + "与「需求 6h、单窗装不下」矛盾");
        }
    }

    // ── ⑦ P4/P5 入口：Phase2 排不下、由 Phase4 修复时，适配器确被调用且结果与关闭一致 ──
    [Fact]
    public async Task P4P5适配器_Phase4修复路径_确被调用且与关闭结果一致()
    {
        var baseline = await new FiniteCapacitySolver { K07AdapterModeOverride = K07AdapterMode.Off }
            .SolveAsync(BuildTwoWindowRequest());
        var adapted = await new FiniteCapacitySolver { K07AdapterModeOverride = K07AdapterMode.Forward }
            .SolveAsync(BuildTwoWindowRequest());

        Assert.True(baseline.Success, baseline.ErrorMessage);
        Assert.True(adapted.Success, adapted.ErrorMessage);

        // 关闭：不得出现 P4/P5 适配器痕迹
        Assert.DoesNotContain(baseline.SolveTraceNotes, n => n.ReasonCode == "K07_SLOT_ADAPTER_P4P5");

        // 开启：P4/P5 入口必须真的被调用过（否则这条用例什么都没验到）
        var note = Assert.Single(adapted.SolveTraceNotes.Where(n => n.ReasonCode == "K07_SLOT_ADAPTER_P4P5"));
        Assert.Equal("Info", note.Level);
        var p4Calls = ParseCount(note.Message, "正排 ", " 次");
        Assert.True(p4Calls >= 1, $"P4/P5 找槽入口未被适配器接管：{note.Message}");

        // 只读边界：最终任务逐项相同（P4 修复结果不因换路径改变）
        Assert.Equal(TaskKeys(baseline), TaskKeys(adapted));
    }

    // ── ⑧ 产品身份：第二件按**真实前产品**取两侧 Setup，槽整体后移一个换型时长 ──
    [Fact]
    public async Task 正排适配器_产品身份_第二件按真实前产品取Setup()
    {
        // 物料1→物料2 在 R1/OP10 上换型 60min；两件各 1h，日历 8h。
        var adapted = await new FiniteCapacitySolver { K07AdapterModeOverride = K07AdapterMode.Forward }
            .SolveAsync(BuildTwoMaterialRequest(setupMinutes: 60m));

        Assert.True(adapted.Success, adapted.ErrorMessage);

        // ⚠ 顺序不预设：Phase5 会在同一资源上按换型/完成时刻做合法重排（两向规则等价时两种次序都合法），
        //   故按**时间序**断言「第二件 = 第一件结束 + 真实换型 60min」，而不是按物料号断言谁在前。
        var tasks = adapted.FinalTasks.OrderBy(t => t.PlannedStartTime).ToArray();
        Assert.Equal(2, tasks.Length);
        Assert.Equal(0m, tasks[0].SetupTime);           // 首件：确无前邻 ⇒ 初始设备状态
        Assert.Equal(D0, tasks[0].PlannedStartTime);
        Assert.Equal(D0.AddHours(1), tasks[0].PlannedEndTime);

        // 第二件的前邻就是第一件 ⇒ Setup 必须取 EXACT 规则 60min（不是 0、也不是「前邻未取到」）。
        Assert.Equal(60m, tasks[1].SetupTime);
        Assert.Equal(D0.AddHours(2), tasks[1].PlannedStartTime);   // 前件结束 + 换型占用
        Assert.Equal(D0.AddHours(3), tasks[1].PlannedEndTime);

        // 同规则下 Off 路径（产品时间线口径）必须给出**逐值相同**的槽：
        //   两条路径身份来源相同（占用表 End ↔ PlannedEndTime），只是评价方式不同。
        var baseline = await new FiniteCapacitySolver { K07AdapterModeOverride = K07AdapterMode.Off }
            .SolveAsync(BuildTwoMaterialRequest(setupMinutes: 60m));
        Assert.True(baseline.Success, baseline.ErrorMessage);
        Assert.Equal(TaskKeys(baseline), TaskKeys(adapted));
    }

    private static string[] TaskKeys(DomainSolveResult r)
        => r.FinalTasks.Select(t => $"{t.SourceDraftId}|{t.OperationCode}|{t.ResourceId}|"
                                    + $"{t.PlannedStartTime:O}|{t.PlannedEndTime:O}|{t.Quantity}").ToArray();

    private static int ParseCount(string text, string prefix, string suffix)
    {
        var i = text.IndexOf(prefix, StringComparison.Ordinal);
        if (i < 0) return -1;
        i += prefix.Length;
        var j = text.IndexOf(suffix, i, StringComparison.Ordinal);
        if (j < 0) return -1;
        return int.TryParse(text[i..j], out var v) ? v : -1;
    }

    // ─────────────────────────── 夹具 ───────────────────────────

    private static DomainSolveRequest BuildRequest(
        double calHours,
        (string Key, decimal Qty)[] demands,
        decimal durationSeconds = 3600m)
    {
        const int deptId = 100;
        const string stage = "STAGE1";
        const string opCode = "OP10";

        var demandList = demands.Select((d, idx) => new LogicalProductionDemand
        {
            LogicalDemandKey = d.Key,
            PlanVersionId = 1L,
            DomainKey = "DOMAIN",
            AllocationSequence = 1,
            DemandKey = d.Key,
            MaterialId = 1,
            FactoryId = 1,
            StartStageCode = stage,
            NetOutputQty = d.Qty,
            PlannedProcessQty = d.Qty,
            RequiredAvailableTime = D1,
            DemandSequence = idx + 1
        }).ToList();

        return Request(deptId, stage, opCode, durationSeconds, demandList,
            new List<ResourceCalendarSlot>
            {
                new() { ResourceId = 1, Start = D0, End = D0.AddHours(calHours), IsAvailable = true }
            });
    }

    private static DomainSolveRequest BuildBackwardRequest(double calHours, decimal qty)
    {
        const int deptId = 100;
        const string stage = "STAGE1";
        const string opCode = "OP10";

        var demand = new LogicalProductionDemand
        {
            LogicalDemandKey = "d1",
            PlanVersionId = 1L,
            DomainKey = "DOMAIN",
            AllocationSequence = 1,
            DemandKey = "d1",
            MaterialId = 1,
            FactoryId = 1,
            StartStageCode = stage,
            NetOutputQty = qty,
            PlannedProcessQty = qty,
            RequiredAvailableTime = D0.AddHours(calHours),   // 倒排锚点
            DemandSequence = 1
        };

        return Request(deptId, stage, opCode, 3600m,
            new List<LogicalProductionDemand> { demand },
            new List<ResourceCalendarSlot>
            {
                new() { ResourceId = 1, Start = D0, End = D0.AddHours(calHours), IsAvailable = true }
            },
            direction: "BACKWARD");
    }

    /// <summary>两片 4h 日历、需求 6h ⇒ 单窗不足 / 累计够（P2 必须不跨窗）。</summary>
    private static DomainSolveRequest BuildTwoWindowRequest()
    {
        const int deptId = 100;
        const string stage = "STAGE1";
        const string opCode = "OP10";

        var demand = new LogicalProductionDemand
        {
            LogicalDemandKey = "d1",
            PlanVersionId = 1L,
            DomainKey = "DOMAIN",
            AllocationSequence = 1,
            DemandKey = "d1",
            MaterialId = 1,
            FactoryId = 1,
            StartStageCode = stage,
            NetOutputQty = 1m,
            PlannedProcessQty = 1m,
            RequiredAvailableTime = D1,
            DemandSequence = 1
        };

        // 21600 秒/件 ⇒ 360 分钟/件；qty=1 ⇒ 6h。
        return Request(deptId, stage, opCode, 21600m,
            new List<LogicalProductionDemand> { demand },
            new List<ResourceCalendarSlot>
            {
                new() { ResourceId = 1, Start = D0, End = D0.AddHours(4), IsAvailable = true },
                new() { ResourceId = 1, Start = D0.AddHours(16), End = D0.AddHours(20), IsAvailable = true }
            });
    }

    /// <summary>
    /// 两件不同产品（物料1 → 物料2）共用 R1/OP10，并带 EXACT 换型规则 `1→2 = setupMinutes`。
    /// 用于验证 P2 生产调用点的**产品身份**（第二件的 Setup 来自真实前邻，而不是 0）。
    /// </summary>
    private static DomainSolveRequest BuildTwoMaterialRequest(decimal setupMinutes)
    {
        const int deptId = 100;
        const string stage = "STAGE1";
        const string opCode = "OP10";
        const int resourceId = 1;

        var demands = new[]
        {
            new LogicalProductionDemand
            {
                LogicalDemandKey = "m1", PlanVersionId = 1L, DomainKey = "DOMAIN",
                AllocationSequence = 1, DemandKey = "m1", MaterialId = 1, FactoryId = 1,
                StartStageCode = stage, NetOutputQty = 1m, PlannedProcessQty = 1m,
                RequiredAvailableTime = D1, DemandSequence = 1
            },
            new LogicalProductionDemand
            {
                LogicalDemandKey = "m2", PlanVersionId = 1L, DomainKey = "DOMAIN",
                AllocationSequence = 2, DemandKey = "m2", MaterialId = 2, FactoryId = 1,
                StartStageCode = stage, NetOutputQty = 1m, PlannedProcessQty = 1m,
                RequiredAvailableTime = D1, DemandSequence = 2
            }
        };

        return new DomainSolveRequest
        {
            LogicalProductionDemands = demands.ToList(),
            CalendarSlots = new List<ResourceCalendarSlot>
            {
                new() { ResourceId = resourceId, Start = D0, End = D0.AddHours(8), IsAvailable = true }
            },
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = D0,
            PlanningEnd = D1,
            RoutingOperations = new List<RoutingOperation>
            {
                new()
                {
                    MaterialId = 1, ProductionDepartmentId = deptId, RouteCode = "DEFAULT", PathId = 1,
                    OperationCode = opCode, StageCode = stage, StandardDuration = 3600m, SetupTime = 0m
                },
                new()
                {
                    MaterialId = 2, ProductionDepartmentId = deptId, RouteCode = "DEFAULT", PathId = 1,
                    OperationCode = opCode, StageCode = stage, StandardDuration = 3600m, SetupTime = 0m
                }
            },
            OperationResourceEligibility = new List<OperationResourceEligibility>
            {
                new()
                {
                    MaterialId = 1, ProductionDepartmentId = deptId, RouteCode = "DEFAULT",
                    OperationCode = opCode, ResourceId = resourceId, Priority = 1, CapacityFactor = 1m
                },
                new()
                {
                    MaterialId = 2, ProductionDepartmentId = deptId, RouteCode = "DEFAULT",
                    OperationCode = opCode, ResourceId = resourceId, Priority = 1, CapacityFactor = 1m
                }
            },
            MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = 1, StageCode = stage, ProductionDepartmentId = deptId },
                new() { MaterialId = 2, StageCode = stage, ProductionDepartmentId = deptId }
            },
            Resources = new List<ResourceDefinition>
            {
                new() { ResourceId = resourceId, ResourceCode = "R1", FactoryCode = "F1", Capacity = 1m }
            },
            MaterialConstraints = new List<MaterialAvailabilitySlice>
            {
                new() { AllocationSequence = 1, MaterialId = 1, FactoryId = 1, Quantity = 1000m, AvailableTime = D0 },
                new() { AllocationSequence = 2, MaterialId = 2, FactoryId = 1, Quantity = 1000m, AvailableTime = D0 }
            },
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters { SchedulingDirection = "FORWARD" },
                BatchPolicies = TestBatchPolicy.Permissive(new[] { 1, 2 }, deptId),
                // 两个方向都给规则：避免「只给 1→2」时优化层把次序改成 2→1（0 换型）而掩盖被测语义。
                SetupTransitionRules = new List<SetupTransitionRuleSnapshot>
                {
                    new()
                    {
                        ProductionDepartmentId = deptId,
                        StageCode = stage,
                        OperationCode = opCode,
                        ResourceId = resourceId,
                        FromMaterialId = 1,
                        ToMaterialId = 2,
                        RuleType = "EXACT",
                        SetupMinutes = setupMinutes
                    },
                    new()
                    {
                        ProductionDepartmentId = deptId,
                        StageCode = stage,
                        OperationCode = opCode,
                        ResourceId = resourceId,
                        FromMaterialId = 2,
                        ToMaterialId = 1,
                        RuleType = "EXACT",
                        SetupMinutes = setupMinutes
                    }
                }
            }
        };
    }

    private static DomainSolveRequest Request(
        int deptId, string stage, string opCode, decimal durationSeconds,
        List<LogicalProductionDemand> demands,
        List<ResourceCalendarSlot> calendar,
        string direction = "FORWARD")
        => new()
        {
            LogicalProductionDemands = demands,
            CalendarSlots = calendar,
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = D0,
            PlanningEnd = D1,
            RoutingOperations = new List<RoutingOperation>
            {
                new()
                {
                    MaterialId = 1,
                    ProductionDepartmentId = deptId,
                    RouteCode = "DEFAULT",
                    PathId = 1,
                    OperationCode = opCode,
                    StageCode = stage,
                    StandardDuration = durationSeconds,
                    SetupTime = 0m
                }
            },
            OperationResourceEligibility = new List<OperationResourceEligibility>
            {
                new()
                {
                    MaterialId = 1,
                    ProductionDepartmentId = deptId,
                    RouteCode = "DEFAULT",
                    OperationCode = opCode,
                    ResourceId = 1,
                    Priority = 1,
                    CapacityFactor = 1m
                }
            },
            MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = 1, StageCode = stage, ProductionDepartmentId = deptId }
            },
            Resources = new List<ResourceDefinition>
            {
                new() { ResourceId = 1, ResourceCode = "R1", FactoryCode = "F1", Capacity = 1m }
            },
            MaterialConstraints = new List<MaterialAvailabilitySlice>
            {
                new()
                {
                    AllocationSequence = 1,
                    MaterialId = 1,
                    FactoryId = 1,
                    Quantity = 1000m,
                    AvailableTime = D0
                }
            },
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters { SchedulingDirection = direction },
                BatchPolicies = TestBatchPolicy.Permissive(new[] { 1 }, deptId)
            }
        };
}
