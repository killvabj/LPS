using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using LPS.APS.Shared.Models;
using Xunit;
using RoutingOperation = LPS.APS.Core.Entities.APS.RoutingOperation;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// Phase5 入口**跨物料时序校正**（`RepairCrossMaterialInversions`）回归测试。
///
/// **2026-12-01 重写（0号位 v2.4 §1 P0 纠偏）**：原实现只平移时间、不按 Calendar WORK 找槽，
/// 会把 Task 放到非工作时间；0号位 判其「不能作为最终合格求解机制」。
/// 新语义：**必须经既有 `FindSlotWithDynamicSetup`/`FindForwardSlot` 找合法日历槽；
/// 找不到或属不可移动 ⇒ 该父件一处不改**（违例留给原硬校验判技术失败，不假造成功）。
///
/// 本文件按 0号位 点名的场景覆盖（多阻挡 / OFF 跨窗 / 不可移动 / 共享第三方 /
/// 已满足不动 / 克隆完整性 / lag）。纯内存、不连库、不重放。
/// </summary>
public class CrossMaterialInversionRepairTests
{
    private static readonly DateTime Work0 = new(2026, 12, 1, 8, 0, 0);     // 当日 WORK 起点
    private static readonly DateTime Work1 = new(2026, 12, 1, 17, 0, 0);    // 当日 WORK 终点
    private const int Dept = 100;

    private static FinalTaskDraft Task(
        string id, string demand, int materialId, int resourceId,
        DateTime start, DateTime end, string op = "M101", string stage = "CN_ASSY",
        decimal quantity = 1m, decimal setupMinutes = 0m)
        => new()
        {
            FinalDraftId = id,
            SourceDraftId = demand,
            MaterialId = materialId,
            FactoryId = 1,
            StageCode = stage,
            OperationCode = op,
            ResourceId = resourceId,
            RouteCode = "R",
            PathId = 1,
            Quantity = quantity,
            PlannedProcessQty = quantity,
            UOM = "PS",
            PlannedStartTime = start,
            PlannedEndTime = end,
            SetupTime = setupMinutes,
            IsCriticalPath = true,
            Duration = (decimal)(end - start).TotalMinutes,
            EffectiveProcessMinutes = (decimal)(end - start).TotalMinutes
        };

    /// <summary>构造约束：父子边 + 指定资源的工作日历。</summary>
    private static ConstraintContext Ctx(
        string parent, string child,
        decimal lagMinutes = 0m,
        IDictionary<int, List<(DateTime, DateTime)>>? calendars = null)
    {
        var c = new ConstraintContext();
        c.CrossMaterialParentToChildren[parent] = new List<string> { child };
        if (lagMinutes != 0m)
        {
            c.CrossMaterialLagMinutes[(parent, child)] = lagMinutes;
        }

        if (calendars is not null)
        {
            foreach (var kv in calendars)
            {
                c.ResourceCalendars[kv.Key] = kv.Value.Select(w => new TimeWindow(w.Item1, w.Item2)).ToList();
            }
        }
        return c;
    }

    private static DomainSolveRequest Req() => new() { PlanningEnd = new DateTime(2027, 1, 1) };

    private static IDictionary<int, List<(DateTime, DateTime)>> Cal(params int[] resources)
        => resources.ToDictionary(r => r, _ => new List<(DateTime, DateTime)> { (Work0, Work1) });

    // ───────── 1) 基本：父件早于子件完工 ⇒ 按日历找到合法槽后移 ─────────
    [Fact]
    public void 父件早于子件完工_按日历找到合法槽后移()
    {
        var childEnd = Work0.AddHours(2);                       // 10:00
        var tasks = new List<FinalTaskDraft>
        {
            Task("P1", "parent", 172051, 900, Work0, Work0.AddMinutes(30)),
            Task("C1", "child", 824097, 901, childEnd.AddHours(-1), childEnd, "J103", "CN_MACH"),
        };

        PhaseFiveCompression.RepairCrossMaterialInversionsForTest(
            tasks, Req(), Ctx("parent", "child", calendars: Cal(900, 901)));

        var p = tasks.Single(x => x.FinalDraftId == "P1");
        Assert.True(p.PlannedStartTime >= childEnd, $"父开工 {p.PlannedStartTime:O} 应 >= 子完工 {childEnd:O}");
        // ★ 关键：必须落在 WORK 内（证明是按日历找槽，不是裸平移）
        Assert.True(p.PlannedStartTime >= Work0 && p.PlannedEndTime <= Work1,
            $"父件 [{p.PlannedStartTime:O}, {p.PlannedEndTime:O}] 落在 WORK [{Work0:O}, {Work1:O}] 之外");
    }

    /// <summary>
    /// 0号位 v2.29 §2.4：「P5 `RepairCrossMaterialInversions` 在 ATS 生成前用账口径的中间路径
    /// 亦应使用**可证明必要份额**（**不可得则不做不安全移动**）」。
    ///
    /// <para>同一夹具，但该边四账自相矛盾（逐父明细 1、边提交 0.5）⇒ **错账**：
    /// 不得再拿 `childEnd + lag` 兜底把父件后移 —— 那是不可证的移动。</para>
    ///
    /// <para>对照：真实无账（连边都没有）时仍按 `childEnd + lag` 合法后移，
    /// 见 `父件早于子件完工_按日历找到合法槽后移`。</para>
    /// </summary>
    [Fact]
    public void 账本错位_不得用childEnd兜底移动父件()
    {
        var childEnd = Work0.AddHours(2);
        var tasks = new List<FinalTaskDraft>
        {
            Task("P1", "parent", 172051, 900, Work0, Work0.AddMinutes(30)),
            Task("C1", "child", 824097, 901, childEnd.AddHours(-1), childEnd, "J103", "CN_MACH"),
        };

        var ctx = Ctx("parent", "child", calendars: Cal(900, 901));
        ctx.CrossMaterialEdges[("parent", "child")] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = "parent", ChildKey = "child", RequiredQty = 1m, LagMinutes = 0m }
        };
        ctx.SharedSupplyCommittedByParentSource[("parent", "child", "TASK:#C1")] = 1m;
        ctx.SharedSupplyConsumedBySource[("child", "TASK:#C1")] = 1m;
        ctx.SharedSupplyConsumedQty["child"] = 1m;
        ctx.SharedSupplyCommittedByEdge[("parent", "child")] = 0.5m;   // 与逐父明细 1 不符 ⇒ 错账

        PhaseFiveCompression.RepairCrossMaterialInversionsForTest(tasks, Req(), ctx);

        var p = tasks.Single(x => x.FinalDraftId == "P1");
        Assert.Equal(Work0, p.PlannedStartTime);   // 不移动：不可证 ⇒ 不做不安全移动
    }

    // ───────── 2) OFF / 跨窗：子件完工在 WORK 末端 ⇒ 不得排到非工作时间 ─────────
    [Fact]
    public void 子件完工晚于当日WORK_不得排到非工作时间()
    {
        var childEnd = Work1;
        var tasks = new List<FinalTaskDraft>
        {
            Task("P1", "parent", 172051, 900, Work0, Work0.AddHours(3)),
            Task("C1", "child", 824097, 901, Work1.AddHours(-1), childEnd, "J103", "CN_MACH"),
        };

        var ctx = Ctx("parent", "child", calendars: new Dictionary<int, List<(DateTime, DateTime)>>
        {
            [900] = new() { (Work0, Work1), (Work1.AddHours(15), Work1.AddHours(24)) },  // 次日 08:00-17:00
            [901] = new() { (Work0, Work1) },
        });

        PhaseFiveCompression.RepairCrossMaterialInversionsForTest(tasks, Req(), ctx);

        var p = tasks.Single(x => x.FinalDraftId == "P1");
        Assert.True(p.PlannedStartTime >= childEnd);
        Assert.False(p.PlannedStartTime >= Work1 && p.PlannedStartTime < Work1.AddHours(15),
            $"父件开工 {p.PlannedStartTime:O} 落在 OFF 时段");
    }

    // ───────── 2b) 两父同资源同新下界：后落位父件必须看见前一个的新占用，不得重叠 ─────────
    [Fact]
    public void 两父同资源同下界_先后落位不得重叠()
    {
        var childEnd = Work0.AddHours(2);    // 10:00
        var tasks = new List<FinalTaskDraft>
        {
            // 两个父件旧槽不同、都在子件完工前；同资源 900、各 30 分钟。
            Task("P1", "parent1", 172051, 900, Work0, Work0.AddMinutes(30)),
            Task("P2", "parent2", 172052, 900, Work0.AddMinutes(30), Work0.AddHours(1)),
            Task("C1", "child", 824097, 901, childEnd.AddHours(-1), childEnd, "J103", "CN_MACH"),
        };

        var ctx = Ctx("parent1", "child", calendars: Cal(900, 901));
        ctx.CrossMaterialParentToChildren["parent2"] = new List<string> { "child" };

        PhaseFiveCompression.RepairCrossMaterialInversionsForTest(tasks, Req(), ctx);

        var p1 = tasks.Single(t => t.FinalDraftId == "P1");
        var p2 = tasks.Single(t => t.FinalDraftId == "P2");
        Assert.True(p1.PlannedStartTime >= childEnd, $"P1 {p1.PlannedStartTime:O}");
        Assert.True(p2.PlannedStartTime >= childEnd, $"P2 {p2.PlannedStartTime:O}");

        var overlap = p1.PlannedStartTime < p2.PlannedEndTime
                      && p2.PlannedStartTime < p1.PlannedEndTime;
        Assert.False(overlap,
            $"父件重叠：P1=[{p1.PlannedStartTime:O},{p1.PlannedEndTime:O}] "
            + $"P2=[{p2.PlannedStartTime:O},{p2.PlannedEndTime:O}]");
    }

    // ───────── 2c) 子件无 Task 但有可信 LT ⇒ 父件仍须后移到其预计完成之后 ─────────
    [Fact]
    public void 子件仅LT且有可信StageTiming_父件仍须后移()
    {
        const int childMaterial = 824097;
        var childLtHours = 4m;
        var tasks = new List<FinalTaskDraft>
        {
            Task("P1", "parent", 172051, 900, Work0, Work0.AddMinutes(30)),
        };

        var request = new DomainSolveRequest
        {
            PlanningStart = Work0,
            PlanningEnd = new DateTime(2027, 1, 1),
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new()
                {
                    LogicalDemandKey = "parent", MaterialId = 172051, FactoryId = 0,
                    NetOutputQty = 1m, PlannedProcessQty = 1m, AllocationSequence = 1
                },
                new()
                {
                    LogicalDemandKey = "child", MaterialId = childMaterial, FactoryId = 0,
                    NetOutputQty = 1m, PlannedProcessQty = 1m, AllocationSequence = 2
                }
            },
            StageLeadTimes = new List<StageLeadTimeFact>
            {
                new()
                {
                    MaterialId = childMaterial, StageCode = "CS1",
                    LeadTimeHours = childLtHours, MatchLevel = "DEPT_EXACT"
                }
            },
            StageSequenceChains = new List<StageSequenceChain>
            {
                new()
                {
                    MaterialId = childMaterial,
                    Stages = new List<StageSequenceStep>
                    {
                        new()
                        {
                            StageCode = "CS1", StageSeq = 1,
                            StageFactoryCode = "F0", StageFactoryId = 0
                        }
                    }
                }
            },
            MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = childMaterial, StageCode = "CS1", ProductionDepartmentId = Dept }
            },
            Resources = new List<ResourceDefinition>
            {
                new() { ResourceId = 900, ResourceCode = "R900", FactoryCode = "F1", Capacity = 1m }
            },
            DepartmentWorkWindows = new[]
            {
                new DepartmentWorkWindow
                {
                    FactoryId = 0, DepartmentId = Dept,
                    Start = Work0, End = Work0.AddDays(30)
                }
            }
        };

        // 用真实 Phase1 建上下文（`EffectiveStages` 等由 builder 填）；
        // 手工 ConstraintContext 的 EffectiveStages 为空，StageTiming 不会出事实。
        var ctx = new PhaseOneConstraintBuilder().BuildConstraints(request);
        ctx.CrossMaterialParentToChildren["parent"] = new List<string> { "child" };
        foreach (var kv in Cal(900))
        {
            ctx.ResourceCalendars[kv.Key] = kv.Value.Select(w => new TimeWindow(w.Item1, w.Item2)).ToList();
        }
        ctx.Request = request;

        var facts = StageTimingNodeBuilder.Build(request, ctx, tasks);
        Assert.True(facts.Any(f => f.LogicalDemandKey == "child"),
            "无 child 的 StageTiming 事实；实际=" + string.Join(",", facts.Select(f => f.LogicalDemandKey)));
        var childFact = facts.First(f => f.LogicalDemandKey == "child");
        Assert.True(childFact.CompletionTimeCertain == true,
            $"child 时间不可信：certain={childFact.CompletionTimeCertain}, terminal={childFact.TerminalFinalDraftId}, t={childFact.CompletionTime:O}");

        PhaseFiveCompression.RepairCrossMaterialInversionsForTest(tasks, request, ctx);

        var p = tasks.Single(t => t.FinalDraftId == "P1");
        var expected = Work0.AddHours((double)childLtHours);
        Assert.True(p.PlannedStartTime >= expected,
            $"父开工 {p.PlannedStartTime:O} 应 >= 子件 LT 预计完成 {expected:O}");
    }

    // ───────── 2d) 同一需求两条独立工序（DAG 无路径）：不得机械串行，可同刻并行 ─────────
    [Fact]
    public void 同需求独立工序_按DAG并行不被单cursor串行()
    {
        var childEnd = Work0.AddHours(2);
        var tasks = new List<FinalTaskDraft>
        {
            Task("P1", "parent", 172051, 900, Work0, Work0.AddMinutes(30), op: "OP1"),
            Task("P2", "parent", 172051, 901, Work0, Work0.AddMinutes(30), op: "OP2"),
            Task("C1", "child", 824097, 902, childEnd.AddHours(-1), childEnd, "J103", "CN_MACH"),
        };

        var request = new DomainSolveRequest
        {
            PlanningStart = Work0,
            PlanningEnd = new DateTime(2027, 1, 1),
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new()
                {
                    LogicalDemandKey = "parent", MaterialId = 172051, FactoryId = 0,
                    NetOutputQty = 1m, PlannedProcessQty = 1m, AllocationSequence = 1,
                    RouteCode = "R", PathId = 1
                },
                new()
                {
                    LogicalDemandKey = "child", MaterialId = 824097, FactoryId = 0,
                    NetOutputQty = 1m, PlannedProcessQty = 1m, AllocationSequence = 2
                }
            },
            // OP1/OP2 之间**无** RoutingDependency ⇒ 独立可并行。
            RoutingOperations = new List<RoutingOperation>
            {
                new()
                {
                    MaterialId = 172051, RouteCode = "R", PathId = 1,
                    OperationCode = "OP1", StageCode = "CN_ASSY", StandardDuration = 1800m
                },
                new()
                {
                    MaterialId = 172051, RouteCode = "R", PathId = 1,
                    OperationCode = "OP2", StageCode = "CN_ASSY", StandardDuration = 1800m
                }
            }
        };

        var ctx = Ctx("parent", "child", calendars: Cal(900, 901, 902));
        ctx.Request = request;

        PhaseFiveCompression.RepairCrossMaterialInversionsForTest(tasks, request, ctx);

        var p1 = tasks.Single(t => t.FinalDraftId == "P1");
        var p2 = tasks.Single(t => t.FinalDraftId == "P2");
        Assert.Equal(childEnd, p1.PlannedStartTime);
        Assert.Equal(childEnd, p2.PlannedStartTime);   // 旧单 cursor 会串到 10:30
    }

    // ───────── 2e) 重排后产品时间线同步：后继/前产品的邻接必须按新位置读 ─────────
    [Fact]
    public void 重排后产品时间线同步_按新位置取前产品()
    {
        var childEnd = Work0.AddHours(2);   // 10:00
        var tasks = new List<FinalTaskDraft>
        {
            Task("P1", "parent", 172051, 900, Work0, Work0.AddMinutes(30)),
            // 同资源既有一条第三方 Task：旧时间线在 10:30 时读到的前产品是它（555）。
            Task("X1", "other", 555, 900, Work0.AddHours(1), Work0.AddHours(1.5)),
            Task("C1", "child", 824097, 901, childEnd.AddHours(-1), childEnd, "J103", "CN_MACH"),
        };

        var ctx = Ctx("parent", "child", calendars: Cal(900, 901));
        PhaseFiveCompression.RepairCrossMaterialInversionsForTest(tasks, Req(), ctx);

        var p = tasks.Single(t => t.FinalDraftId == "P1");
        Assert.True(p.PlannedStartTime >= childEnd, $"P1 {p.PlannedStartTime:O}");

        // 重排后 P1 在 10:00–10:30；时间线必须已重建，10:30 的前产品 = P1 的物料 172051，
        // 而不是旧时间线里的第三方 555。
        var prev = ctx.ProductTimeline.GetPrevMaterial(900, Work0.AddHours(2.5));
        Assert.Equal(172051, prev);
    }

    // ───────── 3) 无可用日历 ⇒ 一处不改（诚实失败，交原硬校验） ─────────
    [Fact]
    public void 无资源日历_不修且时间不变()
    {
        var childEnd = Work0.AddHours(2);
        var tasks = new List<FinalTaskDraft>
        {
            Task("P1", "parent", 172051, 900, Work0, Work0.AddMinutes(30)),
            Task("C1", "child", 824097, 901, childEnd.AddHours(-1), childEnd, "J103", "CN_MACH"),
        };
        var before = (tasks[0].PlannedStartTime, tasks[0].PlannedEndTime);

        PhaseFiveCompression.RepairCrossMaterialInversionsForTest(tasks, Req(), Ctx("parent", "child"));

        Assert.Equal(before, (tasks[0].PlannedStartTime, tasks[0].PlannedEndTime));
        Assert.Equal(Work0, tasks[0].PlannedStartTime);   // 未动
    }

    // ───────── 4) 不可移动（锁定）⇒ 不修 ─────────
    [Fact]
    public void 父件不可移动_不修()
    {
        var childEnd = Work0.AddHours(2);
        var tasks = new List<FinalTaskDraft>
        {
            Task("P1", "parent", 172051, 900, Work0, Work0.AddMinutes(30)),
            Task("C1", "child", 824097, 901, childEnd.AddHours(-1), childEnd, "J103", "CN_MACH"),
        };
        var req = new DomainSolveRequest
        {
            PlanningEnd = new DateTime(2027, 1, 1),
            ExecutionConstraints = new[]
            {
                new ExecutionConstraint { DraftId = "parent", ConstraintType = "LOCK" }
            }
        };

        PhaseFiveCompression.RepairCrossMaterialInversionsForTest(
            tasks, req, Ctx("parent", "child", calendars: Cal(900, 901)));

        Assert.Equal(Work0, tasks.Single(x => x.FinalDraftId == "P1").PlannedStartTime);
    }

    // ───────── 5) 多阻挡：0号位 反例（父 08-10、A 09-10、B 10:30-12） ─────────
    [Fact]
    public void 多阻挡_逐个让位不重叠()
    {
        var childEnd = Work0.AddHours(2);                        // 10:00
        var tasks = new List<FinalTaskDraft>
        {
            Task("P1", "parent", 172051, 900, Work0, Work0.AddHours(2)),
            Task("C1", "child", 824097, 901, childEnd.AddHours(-1), childEnd, "J103", "CN_MACH"),
            Task("A", "otherA", 111, 900, Work0.AddHours(1), Work0.AddHours(2)),        // 09-10
            Task("B", "otherB", 222, 900, Work0.AddHours(2.5), Work0.AddHours(4)),      // 10:30-12
        };

        PhaseFiveCompression.RepairCrossMaterialInversionsForTest(
            tasks, Req(), Ctx("parent", "child", calendars: Cal(900, 901)));

        var p = tasks.Single(x => x.FinalDraftId == "P1");
        Assert.True(p.PlannedStartTime >= childEnd);
        foreach (var id in new[] { "A", "B" })
        {
            var o = tasks.Single(x => x.FinalDraftId == id);
            Assert.False(p.PlannedStartTime < o.PlannedEndTime && o.PlannedStartTime < p.PlannedEndTime,
                $"父件与 {id} 资源时段重叠");
        }
    }

    // ───────── 6) 共享第三方：不从别人的占用里抢槽 ─────────
    [Fact]
    public void 共享第三方占用_父件避开()
    {
        var childEnd = Work0.AddHours(2);
        var tasks = new List<FinalTaskDraft>
        {
            Task("P1", "parent", 172051, 900, Work0, Work0.AddMinutes(30)),
            Task("C1", "child", 824097, 901, childEnd.AddHours(-1), childEnd, "J103", "CN_MACH"),
            Task("X", "sharedThird", 333, 900, childEnd, Work1),   // 占满 10:00-17:00
        };

        var ctx = Ctx("parent", "child", calendars: new Dictionary<int, List<(DateTime, DateTime)>>
        {
            [900] = new() { (Work0, Work1), (Work1.AddHours(15), Work1.AddHours(24)) },
            [901] = new() { (Work0, Work1) },
        });

        PhaseFiveCompression.RepairCrossMaterialInversionsForTest(tasks, Req(), ctx);

        var p = tasks.Single(x => x.FinalDraftId == "P1");
        var x = tasks.Single(t => t.FinalDraftId == "X");
        Assert.False(p.PlannedStartTime < x.PlannedEndTime && x.PlannedStartTime < p.PlannedEndTime,
            "父件与共享第三方重叠");
    }

    // ───────── 7) 已满足约束 ⇒ 一个 Task 都不动 ─────────
    [Fact]
    public void 已满足约束_一个Task都不动()
    {
        var t0 = Work0;
        var tasks = new List<FinalTaskDraft>
        {
            Task("C1", "child", 824097, 901, t0, t0.AddHours(1), "J103", "CN_MACH"),
            Task("P1", "parent", 172051, 900, t0.AddHours(2), t0.AddHours(3)),
        };
        var before = tasks.Select(x => (x.PlannedStartTime, x.PlannedEndTime)).ToList();

        PhaseFiveCompression.RepairCrossMaterialInversionsForTest(
            tasks, Req(), Ctx("parent", "child", calendars: Cal(900, 901)));

        Assert.Equal(before, tasks.Select(x => (x.PlannedStartTime, x.PlannedEndTime)).ToList());
    }

    // ───────── 8) 克隆完整性：关键路径与 Duration 不被清零 ─────────
    [Fact]
    public void 克隆不漏字段_关键路径与Duration保留()
    {
        var childEnd = Work0.AddHours(2);
        var tasks = new List<FinalTaskDraft>
        {
            Task("P1", "parent", 172051, 900, Work0, Work0.AddMinutes(30)),
            Task("C1", "child", 824097, 901, childEnd.AddHours(-1), childEnd, "J103", "CN_MACH"),
        };

        PhaseFiveCompression.RepairCrossMaterialInversionsForTest(
            tasks, Req(), Ctx("parent", "child", calendars: Cal(900, 901)));

        var p = tasks.Single(x => x.FinalDraftId == "P1");
        Assert.True(p.IsCriticalPath, "IsCriticalPath 不得被克隆清零");
        Assert.Equal(30m, p.Duration!.Value);
        Assert.Equal(TimeSpan.FromMinutes(30), p.PlannedEndTime - p.PlannedStartTime);
    }

    // ───────── 9) lag：父件开工含 lag ─────────
    [Fact]
    public void 带Lag_父件开工含lag()
    {
        var childEnd = Work0.AddHours(2);
        var tasks = new List<FinalTaskDraft>
        {
            Task("P1", "parent", 172051, 900, Work0, Work0.AddMinutes(30)),
            Task("C1", "child", 824097, 901, childEnd.AddHours(-1), childEnd, "J103", "CN_MACH"),
        };

        PhaseFiveCompression.RepairCrossMaterialInversionsForTest(
            tasks, Req(), Ctx("parent", "child", lagMinutes: 60m, calendars: Cal(900, 901)));

        var p = tasks.Single(x => x.FinalDraftId == "P1");
        Assert.True(p.PlannedStartTime >= childEnd.AddHours(1),
            $"父开工 {p.PlannedStartTime:O} 应 >= 子完工+60min {childEnd.AddHours(1):O}");
    }

    // ═════════════════════════════════════════════════════════════════════
    // 2026-12-02：按 0号位 v2.6 §3「13 组安全门禁」补齐 Repair 层反例。
    //   ⚠ 每组断言的是**实际结果**（时间/占用/身份），不是只看调用返回。
    //   需要完整 K 机制才能满足的组标 Skip=BLOCKED，并在正文写清缺什么。
    // ═════════════════════════════════════════════════════════════════════

    /// <summary>§3「多阻挡与短窗」：6 分钟短窗（10:00-10:30）存在时不得误拒。</summary>
    [Fact]
    public void 多阻挡短窗_6分钟父件用中间空档不误拒()
    {
        var childEnd = Work0.AddHours(2);                       // 10:00
        var tasks = new List<FinalTaskDraft>
        {
            Task("P1", "parent", 172051, 900, Work0, Work0.AddMinutes(6)),   // 6min
            Task("C1", "child", 824097, 901, childEnd.AddHours(-1), childEnd, "J103", "CN_MACH"),
            Task("A", "otherA", 111, 900, Work0.AddHours(1), Work0.AddHours(2)),        // 09-10
            Task("B", "otherB", 222, 900, Work0.AddHours(2.5), Work0.AddHours(4)),      // 10:30-12
        };

        PhaseFiveCompression.RepairCrossMaterialInversionsForTest(
            tasks, Req(), Ctx("parent", "child", calendars: Cal(900, 901)));

        var p = tasks.Single(x => x.FinalDraftId == "P1");
        Assert.True(p.PlannedStartTime >= childEnd, $"父开工 {p.PlannedStartTime:O} 应 >= 子完工 {childEnd:O}");
        // ★ 10:00-10:30 是合法空档，6min 任务必须用上它，而不是被 10:30-12 的 B 误拒到 12:00 后
        Assert.Equal(childEnd, p.PlannedStartTime);
        Assert.Equal(childEnd.AddMinutes(6), p.PlannedEndTime);
        foreach (var id in new[] { "A", "B" })
        {
            var o = tasks.Single(x => x.FinalDraftId == id);
            Assert.False(p.PlannedStartTime < o.PlannedEndTime && o.PlannedStartTime < p.PlannedEndTime,
                $"父件与 {id} 资源时段重叠");
        }
    }

    /// <summary>
    /// §3「OFF/合法跨 WORK 窗」**安全侧**：需要跨窗时，当前不得伪造一个落在 OFF 的槽。
    /// 合法跨窗本身见下面的 BLOCKED 用例。
    /// </summary>
    [Fact]
    public void 需跨窗时_不得伪造非法时间()
    {
        var childEnd = Work0.AddHours(2);                       // 10:00
        var nextDay = Work1.AddHours(15);                       // 次日 08:00
        var tasks = new List<FinalTaskDraft>
        {
            // 父件 540min（9h），当天剩 7h（10:00-17:00）装不下
            Task("P1", "parent", 172051, 900, Work0, Work1),
            Task("C1", "child", 824097, 901, childEnd.AddHours(-1), childEnd, "J103", "CN_MACH"),
        };
        var ctx = Ctx("parent", "child", calendars: new Dictionary<int, List<(DateTime, DateTime)>>
        {
            [900] = new() { (Work0, Work1), (nextDay, nextDay.AddHours(9)) },
            [901] = new() { (Work0, Work1) },
        });

        PhaseFiveCompression.RepairCrossMaterialInversionsForTest(tasks, Req(), ctx);

        var p = tasks.Single(x => x.FinalDraftId == "P1");
        // 无论修或不修，结果都必须整体落在某个真实日历窗内（不得落在 OFF）
        var inWork = (p.PlannedStartTime >= Work0 && p.PlannedEndTime <= Work1)
                  || (p.PlannedStartTime >= nextDay && p.PlannedEndTime <= nextDay.AddHours(9));
        Assert.True(inWork, $"父件 [{p.PlannedStartTime:O}, {p.PlannedEndTime:O}] 落在 OFF");
    }

    /// <summary>
    /// §3「合法跨 WORK 窗」**能力侧**：833.25min/540min 这类『时长 &gt; 单窗』的父件，
    /// 应能在相邻合法 WORK 窗内跨窗排下（PV195 已有 `CrossWindowSlotLocator`），
    /// 不能因为单窗装不下就整件拒绝。
    /// <para><b>BLOCKED</b>：当前 `RepairCrossMaterialInversions` 只在
    /// <c>ConstraintContext.AllowCrossWindowSlot==true</c> 时才走跨窗（该开关默认 false，
    /// 生产上只有 Phase4 对「出来 0 个 Task」的批临时置 true）。
    /// 统一找槽/插空/跨窗属 K07，未获批前不改核心机制 ⇒ 本组保持未通过门禁。</para>
    /// </summary>
    [Fact]
    public void 跨窗任务_合法跨窗修复()
    {
        var childEnd = Work0.AddHours(2);
        var nextDay = Work1.AddHours(15);
        var tasks = new List<FinalTaskDraft>
        {
            Task("P1", "parent", 172051, 900, Work0, Work1),      // 540min
            Task("C1", "child", 824097, 901, childEnd.AddHours(-1), childEnd, "J103", "CN_MACH"),
        };
        var ctx = Ctx("parent", "child", calendars: new Dictionary<int, List<(DateTime, DateTime)>>
        {
            [900] = new() { (Work0, Work1), (nextDay, nextDay.AddHours(9)) },
            [901] = new() { (Work0, Work1) },
        });
        // K07 限定开发（v1.31 §5「跨窗统一机制…立即补受控生产入口反例」）：
        //   受控开启跨窗，由既有 `FindForwardSlot → CrossWindowSlotLocator` 在真实日历上落槽。
        ctx.AllowCrossWindowSlot = true;

        PhaseFiveCompression.RepairCrossMaterialInversionsForTest(tasks, Req(), ctx);

        var p = tasks.Single(x => x.FinalDraftId == "P1");
        Assert.True(p.PlannedStartTime >= childEnd, $"父开工 {p.PlannedStartTime:O} 应 >= 子完工 {childEnd:O}");
        Assert.True(p.PlannedEndTime - p.PlannedStartTime >= TimeSpan.FromHours(9) - TimeSpan.FromMinutes(1),
            "跨窗后总有效工时应仍为 540min");
    }

    /// <summary>§3「锁定及外 Domain 固定块」：外域块占 10:00-12:00，父件不得覆盖它。</summary>
    [Fact]
    public void 外域固定块_父件不覆盖()
    {
        var childEnd = Work0.AddHours(2);
        var tasks = new List<FinalTaskDraft>
        {
            Task("P1", "parent", 172051, 900, Work0, Work0.AddMinutes(30)),
            Task("C1", "child", 824097, 901, childEnd.AddHours(-1), childEnd, "J103", "CN_MACH"),
        };
        var ctx = Ctx("parent", "child", calendars: Cal(900, 901));
        ctx.ResourceBlocks[900] = new List<ResourceBlockInfo>
        {
            new() { ResourceId = 900, StartTime = childEnd, EndTime = childEnd.AddHours(2), Reason = "EXTERNAL_DOMAIN" }
        };

        PhaseFiveCompression.RepairCrossMaterialInversionsForTest(tasks, Req(), ctx);

        var p = tasks.Single(x => x.FinalDraftId == "P1");
        Assert.True(p.PlannedStartTime >= childEnd.AddHours(2),
            $"父开工 {p.PlannedStartTime:O} 应避让外域固定块 10:00-12:00");
        Assert.True(p.PlannedEndTime <= Work1, "父件仍须落在 WORK 内");
    }

    /// <summary>§3「锁定身份保持」：锁定的 Task 时段/身份/数量一处不动（普通第三方 Task 不能代替）。</summary>
    [Fact]
    public void 锁定身份时段数量_全部保持()
    {
        var childEnd = Work0.AddHours(2);
        var locked = Task("LOCK", "lockedDemand", 172051, 900, Work0, Work0.AddHours(1), quantity: 7m);
        var tasks = new List<FinalTaskDraft>
        {
            locked,
            Task("C1", "child", 824097, 901, childEnd.AddHours(-1), childEnd, "J103", "CN_MACH"),
            Task("P1", "parent", 172051, 900, Work0, Work0.AddMinutes(30)),
        };
        var req = new DomainSolveRequest
        {
            PlanningEnd = new DateTime(2027, 1, 1),
            ExecutionConstraints = new[]
            {
                new ExecutionConstraint { DraftId = "lockedDemand", ConstraintType = "LOCK" }
            }
        };

        PhaseFiveCompression.RepairCrossMaterialInversionsForTest(
            tasks, req, Ctx("parent", "child", calendars: Cal(900, 901)));

        var l = tasks.Single(x => x.FinalDraftId == "LOCK");
        Assert.Equal(Work0, l.PlannedStartTime);
        Assert.Equal(Work0.AddHours(1), l.PlannedEndTime);
        Assert.Equal(900, l.ResourceId);
        Assert.Equal(7m, l.Quantity);
    }

    /// <summary>§3「无日历及未知事实」：日历键存在但为空列表（装载缺失）同样不得伪造。</summary>
    [Fact]
    public void 日历键存在但为空_不伪造()
    {
        var childEnd = Work0.AddHours(2);
        var tasks = new List<FinalTaskDraft>
        {
            Task("P1", "parent", 172051, 900, Work0, Work0.AddMinutes(30)),
            Task("C1", "child", 824097, 901, childEnd.AddHours(-1), childEnd, "J103", "CN_MACH"),
        };
        var ctx = Ctx("parent", "child", calendars: new Dictionary<int, List<(DateTime, DateTime)>>
        {
            [900] = new List<(DateTime, DateTime)>(),   // 键存在、无窗 = 装载缺失
            [901] = new() { (Work0, Work1) },
        });

        PhaseFiveCompression.RepairCrossMaterialInversionsForTest(tasks, Req(), ctx);

        var p = tasks.Single(x => x.FinalDraftId == "P1");
        Assert.Equal(Work0, p.PlannedStartTime);       // 不修，保持原样
    }

    /// <summary>§3「三层祖先及多父」：子件后移须经多轮传播到祖父，不得只修一层。</summary>
    [Fact]
    public void 三层祖先_祖父随父件后移()
    {
        var childEnd = Work0.AddHours(4);                       // 12:00
        var tasks = new List<FinalTaskDraft>
        {
            Task("GP", "grandparent", 333, 902, Work0, Work0.AddHours(1)),
            Task("P1", "parent", 172051, 900, Work0, Work0.AddMinutes(30)),
            Task("C1", "child", 824097, 901, childEnd.AddHours(-1), childEnd, "J103", "CN_MACH"),
        };
        var ctx = new ConstraintContext();
        ctx.CrossMaterialParentToChildren["grandparent"] = new List<string> { "parent" };
        ctx.CrossMaterialParentToChildren["parent"] = new List<string> { "child" };
        foreach (var r in new[] { 900, 901, 902 })
            ctx.ResourceCalendars[r] = new List<TimeWindow> { new(Work0, Work1) };

        PhaseFiveCompression.RepairCrossMaterialInversionsForTest(tasks, Req(), ctx);

        var p = tasks.Single(x => x.FinalDraftId == "P1");
        var gp = tasks.Single(x => x.FinalDraftId == "GP");
        Assert.True(p.PlannedStartTime >= childEnd, "父件应先被推到子件完工之后");
        Assert.True(gp.PlannedStartTime >= p.PlannedEndTime,
            $"祖父 {gp.PlannedStartTime:O} 应 >= 父件完工 {p.PlannedEndTime:O}（三层传播）");
    }

    /// <summary>§3「候选失败回滚」：父件多 Task 里任一找槽失败 ⇒ 全部不变（原子性）。</summary>
    [Fact]
    public void 候选失败_全部回滚不留半成品()
    {
        var childEnd = Work0.AddHours(2);
        var tasks = new List<FinalTaskDraft>
        {
            Task("P1a", "parent", 172051, 900, Work0, Work0.AddMinutes(30)),
            Task("P1b", "parent", 172052, 901, Work0, Work0.AddMinutes(30)),
            Task("C1", "child", 824097, 902, childEnd.AddHours(-1), childEnd, "J103", "CN_MACH"),
        };
        var ctx = Ctx("parent", "child", calendars: new Dictionary<int, List<(DateTime, DateTime)>>
        {
            [900] = new() { (Work0, Work1) },
            [901] = new List<(DateTime, DateTime)>(),   // 第二个父件 Task 无日历 ⇒ 必失败
            [902] = new() { (Work0, Work1) },
        });

        PhaseFiveCompression.RepairCrossMaterialInversionsForTest(tasks, Req(), ctx);

        foreach (var id in new[] { "P1a", "P1b" })
        {
            var t = tasks.Single(x => x.FinalDraftId == id);
            Assert.Equal(Work0, t.PlannedStartTime);
            Assert.Equal(Work0.AddMinutes(30), t.PlannedEndTime);
        }
    }

    /// <summary>§3「旧快照更新」：第三方共享批已被移到 t2 时，父件必须读新完工时间、不得继续引用 t1。</summary>
    [Fact]
    public void 共享批已后移_父件按新完工时间排()
    {
        var t1 = Work0.AddHours(1);
        var t2 = Work0.AddHours(3);
        var tasks = new List<FinalTaskDraft>
        {
            Task("P1", "parent", 172051, 900, Work0, Work0.AddMinutes(30)),
            Task("C1", "child", 824097, 901, t2.AddMinutes(-30), t2, "J103", "CN_MACH"),  // 已从 t1 移到 t2
        };

        PhaseFiveCompression.RepairCrossMaterialInversionsForTest(
            tasks, Req(), Ctx("parent", "child", calendars: Cal(900, 901)));

        var p = tasks.Single(x => x.FinalDraftId == "P1");
        Assert.True(p.PlannedStartTime >= t2,
            $"父开工 {p.PlannedStartTime:O} 应 >= 新完工 {t2:O}（不得用旧快照 {t1:O}）");
    }

    /// <summary>§3「Setup 两侧及最终校验」：后移后 Setup + 加工都必须落在 WORK 内。</summary>
    [Fact]
    public void Setup两侧_Setup与加工都在WORK内()
    {
        var childEnd = Work0.AddHours(2);
        // Setup 08:00-08:30，加工 08:30-09:00
        var p = Task("P1", "parent", 172051, 900, Work0.AddMinutes(30), Work0.AddHours(1), setupMinutes: 30m);
        var tasks = new List<FinalTaskDraft>
        {
            p,
            Task("C1", "child", 824097, 901, childEnd.AddHours(-1), childEnd, "J103", "CN_MACH"),
        };

        PhaseFiveCompression.RepairCrossMaterialInversionsForTest(
            tasks, Req(), Ctx("parent", "child", calendars: Cal(900, 901)));

        var moved = tasks.Single(x => x.FinalDraftId == "P1");
        var occStart = moved.PlannedStartTime.AddMinutes(-(double)moved.SetupTime);
        Assert.True(occStart >= Work0, $"Setup 起点 {occStart:O} 早于 WORK 起点");
        Assert.True(moved.PlannedEndTime <= Work1, $"加工终点 {moved.PlannedEndTime:O} 超出 WORK");
        Assert.True(moved.PlannedStartTime >= childEnd, "父件加工开工仍须 >= 子件完工");
    }

    /// <summary>
    /// §3「共享第三方与同需求并行」：同一需求的两个合法并行 Task（不同资源、同时开工）
    /// 不得被校正机械串行化。
    /// <para>2026-12-03（r14681）：`TryReplanDemandAfter` 已按真实 Routing DAG 分层、取消单 cursor
    /// ⇒ 本用例解除 BLOCKED，按原断言执行。</para>
    /// </summary>
    [Fact]
    public void 同需求并行工序_不被机械串行()
    {
        var childEnd = Work0.AddHours(2);
        var tasks = new List<FinalTaskDraft>
        {
            Task("P1a", "parent", 172051, 900, Work0, Work0.AddMinutes(30)),
            Task("P1b", "parent", 172052, 902, Work0, Work0.AddMinutes(30)),
            Task("C1", "child", 824097, 901, childEnd.AddHours(-1), childEnd, "J103", "CN_MACH"),
        };

        PhaseFiveCompression.RepairCrossMaterialInversionsForTest(
            tasks, Req(), Ctx("parent", "child", calendars: Cal(900, 901, 902)));

        var a = tasks.Single(x => x.FinalDraftId == "P1a");
        var b = tasks.Single(x => x.FinalDraftId == "P1b");
        Assert.Equal(childEnd, a.PlannedStartTime);
        Assert.Equal(childEnd, b.PlannedStartTime);   // 原为并行 ⇒ 修复后仍应并行
    }

    // ── 组合反例：锁定父件 + 可移动父件 + 共享第三方同轮 ──
    //   锁定父件必须原样不动；可移动父件后移时必须避让第三方占用；留痕为 PARTIAL。
    [Fact]
    public void 锁定与可移动父件同轮_只修可移动且避让第三方()
    {
        var childEnd = Work0.AddHours(2);   // 10:00
        var tasks = new List<FinalTaskDraft>
        {
            Task("P1", "parent1", 172051, 900, Work0, Work0.AddMinutes(30)),
            Task("P2", "parent2", 172052, 900, Work0.AddMinutes(30), Work0.AddHours(1)),
            // 共享第三方占用 10:00–10:30 ⇒ 可移动父件必须避让到 10:30 之后。
            Task("X1", "other", 555, 900, childEnd, childEnd.AddMinutes(30)),
            Task("C1", "child", 824097, 901, childEnd.AddHours(-1), childEnd, "J103", "CN_MACH"),
        };

        var request = new DomainSolveRequest
        {
            PlanningEnd = new DateTime(2027, 1, 1),
            ExecutionConstraints = new[]
            {
                new ExecutionConstraint
                {
                    DraftId = "parent2", ResourceId = 900,
                    LockedStart = Work0.AddMinutes(30), LockedEnd = Work0.AddHours(1)
                }
            }
        };

        var ctx = Ctx("parent1", "child", calendars: Cal(900, 901));
        ctx.CrossMaterialParentToChildren["parent2"] = new List<string> { "child" };

        var lockedBefore = (tasks[1].PlannedStartTime, tasks[1].PlannedEndTime);
        var thirdBefore = (tasks[2].PlannedStartTime, tasks[2].PlannedEndTime);

        PhaseFiveCompression.RepairCrossMaterialInversionsForTest(tasks, request, ctx);

        var p1 = tasks.Single(t => t.FinalDraftId == "P1");
        Assert.True(p1.PlannedStartTime >= childEnd.AddMinutes(30),
            $"可移动父件 {p1.PlannedStartTime:O} 应避让第三方 10:00–10:30");

        var p2 = tasks.Single(t => t.FinalDraftId == "P2");
        Assert.Equal(lockedBefore, (p2.PlannedStartTime, p2.PlannedEndTime));   // 锁定父件不动

        var third = tasks.Single(t => t.FinalDraftId == "X1");
        Assert.Equal(thirdBefore, (third.PlannedStartTime, third.PlannedEndTime)); // 第三方不被覆盖

        var note = Assert.Single(ctx.TraceNotes.Where(
            n => n.ReasonCode == "P5_CROSS_MATERIAL_REPAIR_PARTIAL"));
        Assert.Contains("后移 1 个父件", note.Message);
        Assert.Contains("1 个父件无法安全落位", note.Message);
    }

    /// <summary>
    /// §3「预算/取消退出」：`MaxCrossMaterialRepairs` 只是技术停止，
    /// 必须留 CAPPED 痕迹、Level=Error，且不伪造「全部修好」。
    /// <para>2026-12-03：上限改为可注入（测试钩子显式传 1），解除 BLOCKED。</para>
    /// </summary>
    [Fact]
    public void 技术预算退出_留痕且不伪造成功()
    {
        var childEnd = Work0.AddHours(2);
        var tasks = new List<FinalTaskDraft>
        {
            Task("P1", "parent1", 172051, 900, Work0, Work0.AddMinutes(30)),
            Task("P2", "parent2", 172052, 902, Work0, Work0.AddMinutes(30)),
            Task("C1", "child", 824097, 901, childEnd.AddHours(-1), childEnd, "J103", "CN_MACH"),
        };

        var ctx = Ctx("parent1", "child", calendars: Cal(900, 901, 902));
        ctx.CrossMaterialParentToChildren["parent2"] = new List<string> { "child" };

        // 两个父件都需后移，但技术上限只允许修 1 个 ⇒ 必须 CAPPED 留痕。
        PhaseFiveCompression.RepairCrossMaterialInversionsForTest(
            tasks, Req(), ctx, maxRepairs: 1);

        var note = Assert.Single(ctx.TraceNotes.Where(
            n => n.ReasonCode == "P5_CROSS_MATERIAL_REPAIR_CAPPED"));
        Assert.Equal("Error", note.Level);
        Assert.Contains("已触及技术上限 1", note.Message);
        Assert.Contains("剩余违例未处理", note.Message);

        // 只修了 1 个：另一个必须保持原样（不伪造全部成功）。
        var moved = tasks.Count(t =>
            t.FinalDraftId is "P1" or "P2" && t.PlannedStartTime >= childEnd);
        Assert.Equal(1, moved);
    }
}
