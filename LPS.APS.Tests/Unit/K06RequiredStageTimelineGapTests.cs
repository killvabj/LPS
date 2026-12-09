using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **2号位 2026-12-08 §五 指出的口径洞（1号位核证）**：
/// 子件 `WIP-C2Q25-29-AJ077`（物料 825955）的链末端要求 `RequiredStageCode = CN_SURF`，
/// 但该子件在 `CN_SURF` **没有任何工序**（真实工序段在 `BJ_SURF`）。
///
/// <para>⚠ **2026-12-09 二次更正（2号位 回执更正了我）**：DB `RoutingOperation` 里 825955 有
/// `BJ_MACH`（6 道）**和 `BJ_SURF`（2 道：B102/B103，生产部门 1057）**。
/// 2号位 的附件只覆盖 **BOM Stage 链上的段**（`BJ_MACH` / `CN_SURF`），所以附件里看不到 `BJ_SURF`。</para>
///
/// <para>我此前把「附件里没有」推断成「DB 里不存在」，**是错的，已撤回**。
/// 真实形态是「**工艺卡挂别厂**」：实际工序在 `BJ_SURF`（BJ 厂、部门 1057），
/// BOM 必经段却是 `CN_SURF`（CN 厂、部门 1013，time-only）。这正是本组用例要钉的形态。</para>
///
/// <para>`BuildTimeline` 对非空 `requiredStageCode` 会**只取该 Stage 的 Task**：</para>
/// <code>
/// var scoped = string.IsNullOrEmpty(requiredStageCode)
///     ? childTasks
///     : childTasks.Where(t => t.StageCode == requiredStageCode);
/// </code>
/// <para>⇒ 子件在 BJ_MACH 的产出（11-24 完工）**一条都进不了供给时间线**。
/// 台账于是只能看到非 Task 供给（库存/在途），本次落到 12-10 —— 比真实可供给时点晚了半个月。</para>
///
/// <para>本组用例把这个结构洞钉成**可回归的事实**：不是推测，是可执行的反证。
/// 纯内存、不连库。</para>
/// </summary>
public sealed class K06RequiredStageTimelineGapTests
{
    private static readonly DateTime D0 = new(2026, 11, 1, 8, 0, 0);
    private static readonly DateTime ChildDone = new(2026, 11, 24, 8, 24, 1);
    private static readonly DateTime LateSupply = new(2026, 12, 10, 9, 0, 0);
    private const string Child = "999726_7108";
    private const string Parent = "999726_7102";

    private static DomainSolveRequest Request(string? childRequiredStage, decimal? childSurfLtHours = null,
        string childSurfMatchLevel = "GLOBAL_STAGE_DEFAULT", bool childSurfIsLeadTimeOnly = true,
        IReadOnlyList<DepartmentWorkWindow>? workWindows = null,
        StageLeadTimeFact? extraLeadTime = null) => new()
    {
        PlanVersionId = 1,
        DomainKey = "DOMAIN",
        PlanningStart = D0,
        PlanningEnd = D0.AddDays(60),
        LogicalProductionDemands = new List<LogicalProductionDemand>
        {
            new()
            {
                LogicalDemandKey = Child, DemandKey = "D7108", AllocationSequence = 1, MaterialId = 825955,
                FactoryId = 1, StartStageCode = "BJ_MACH", RequiredStageCode = childRequiredStage,
                NetOutputQty = 100m, PlannedProcessQty = 100m, DemandSequence = 1,
                RequiredAvailableTime = LateSupply, QuantityAuthority = QuantityAuthorityValues.None
            },
            new()
            {
                LogicalDemandKey = Parent, DemandKey = "D7102", AllocationSequence = 2, MaterialId = 231261,
                FactoryId = 1, StartStageCode = "CN_ASSY", NetOutputQty = 50m, PlannedProcessQty = 50m,
                DemandSequence = 2, RequiredAvailableTime = LateSupply,
                QuantityAuthority = QuantityAuthorityValues.None
            }
        },
        AllocationLineage = new List<AllocationLineage>
        {
            // 子件是纯生产件（PSA 0 行），这里只放一笔「在途」代表非 Task 供给事实。
            new()
            {
                AllocationSequence = 3, DemandKey = "D7108", MaterialId = 825955,
                SupplyType = "WIP", SupplyKey = "IN-TRANSIT", Quantity = 100m, AvailableTime = LateSupply
            }
        },
        // 链尾兜底用：子件必要 Stage 的真实 LT（不传 ⇒ 空表 ⇒ 走「缺 LT 不产事件」）。
        // ⚠ `MatchLevel` 必须一起给：契约（`DomainSolveRequest.cs:101`）要求消费侧认 `MatchLevel`，
        //   空串/值域外都按 `STAGE_LEADTIME_MISSING` 处置（与 `StageTimingNodeBuilder.ResolveLeadTime` 同源）。
        StageLeadTimes = BuildLeadTimes(childSurfLtHours, childSurfMatchLevel, childSurfIsLeadTimeOnly, extraLeadTime),
        DepartmentWorkWindows = workWindows ?? Array.Empty<DepartmentWorkWindow>()
    };

    private static List<StageLeadTimeFact> BuildLeadTimes(
        decimal? childSurfLtHours,
        string childSurfMatchLevel,
        bool childSurfIsLeadTimeOnly,
        StageLeadTimeFact? extraLeadTime)
    {
        var facts = new List<StageLeadTimeFact>();
        if (childSurfLtHours is decimal lt)
        {
            facts.Add(new StageLeadTimeFact
            {
                MaterialId = 825955, StageCode = "CN_SURF",
                LeadTimeHours = lt, MatchLevel = childSurfMatchLevel,
                IsLeadTimeOnly = childSurfIsLeadTimeOnly
            });
        }

        if (extraLeadTime is not null) facts.Add(extraLeadTime);
        return facts;
    }

    private static List<FinalTaskDraft> ChildTasks() => new()
    {
        new()
        {
            FinalDraftId = "UP", SourceDraftId = Child, MaterialId = 825955,
            StageCode = "BJ_MACH", OperationCode = "J703", RouteCode = "NC", PathId = 7,
            ExecutionBatchDraftKey = "EB|999726_7108|001",
            PlannedStartTime = ChildDone.AddHours(-2), PlannedEndTime = ChildDone, Quantity = 100m
        }
    };

    /// <summary>
    /// **洞本身**：必要 Stage = `CN_SURF`（子件没有该 Stage 的任何 Task）⇒
    /// 子件 BJ_MACH 的产出**不进入**供给时间线。
    /// </summary>
    [Fact]
    public void 必要Stage无工序_子件产出被时间线完全过滤()
    {
        var timeline = SharedSupplyLedger.BuildTimelineForDemand(
            Request("CN_SURF"), ChildTasks(), Child);

        Assert.DoesNotContain(timeline, e => e.SourceId.StartsWith("TASK:", StringComparison.Ordinal));
        // 只剩非 Task 供给（这里是在途 12-10）
        var only = Assert.Single(timeline);
        Assert.Equal(LateSupply, only.At);
    }

    /// <summary>对照：必要 Stage 为空（全工艺完成才可供）⇒ 子件 BJ_MACH 产出**正常计入** 11-24。</summary>
    [Fact]
    public void 必要Stage为空_子件产出正常计入()
    {
        var timeline = SharedSupplyLedger.BuildTimelineForDemand(
            Request(null), ChildTasks(), Child);

        Assert.Contains(timeline, e =>
            e.SourceId.StartsWith("TASK:", StringComparison.Ordinal) && e.At == ChildDone);
    }

    /// <summary>
    /// **后果**：台账齐套时点被推到 12-10（而不是子件真实的 11-24 完工）。
    /// 这正是 PV999726 的 `need=2026-12-10 09:00` 与 `upEnd=2026-11-24 08:24:01` 相差半个月的形态。
    /// </summary>
    [Fact]
    public void 必要Stage无工序_台账齐套时点被推到在途日期()
    {
        var constraints = new ConstraintContext();
        constraints.CrossMaterialEdges[(Parent, Child)] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = Parent, ChildKey = Child, RequiredQty = 50m, LagMinutes = 0m }
        };
        constraints.SharedSupplyCommittedByEdge[(Parent, Child)] = 50m;
        constraints.SharedSupplyConsumedQty[Child] = 50m;
        constraints.SharedSupplyConsumedBySource[(Child, "LINEAGE:3")] = 50m;
        constraints.SharedSupplyCommittedByParentSource[(Parent, Child, "LINEAGE:3")] = 50m;

        var ready = PhaseFiveCompression.ComputeLedgerReadyTimesForTest(
            Request("CN_SURF"), ChildTasks(), constraints);

        Assert.True(ready.ContainsKey((Parent, Child)));
        Assert.Equal(LateSupply, ready[(Parent, Child)]);     // 12-10，而不是子件 11-24 的真实完工
    }

    // ── 0号位 v2.28 §一（甲）链尾兜底 ─────────────────────────────────────────
    //   `BuildRoutelessLeadSteps` 对**链尾无 Routing 段不登记**，而 CN_SURF 正是链尾必经段。
    //   甲 的口径是「以真实 StageLeadTimeParam + 实际必要前序 + 适用 WORK 窗口」，不依赖 leg 登记。
    //   故传入 constraints 后，应直接按 (MaterialId, StageCode) 命中 LT 产出完成证据。

    // ── 0号位 v2.29 §2.2：纯 LT 段必须按「已选真实链 + time-only 身份 + 完整必要 OP/DAG」逐条可证 ──
    //   旧夹具 `new ConstraintContext()`（**无图**）在新口径下证明不了必要 OP/DAG ⇒ 不产事件。
    //   要验证「可证时产事件」，必须先给出子件真实路径图；无图的负例见本组末尾。

    private const string ChildBatch = "EB|999726_7108|001";
    private const string ChildRoute = "NC";
    private const int ChildPathId = 7;

    /// <summary>
    /// 造子件真实路径图。`ops` 为空 ⇒ **无图**（供「不可证 ⇒ 不产事件」的负例）。
    /// `edges` 为 `(前驱, 后继)` 工序对，用来决定 DAG 汇点（链尾身份）唯一性。
    /// </summary>
    private static ConstraintContext Constraints(
        (string Stage, string Op)[]? ops = null,
        ((string Stage, string Op) From, (string Stage, string Op) To)[]? edges = null)
    {
        var constraints = new ConstraintContext();
        if (ops is null || ops.Length == 0) return constraints;

        var graph = new RoutingGraph();
        foreach (var (stage, op) in ops)
        {
            graph.Operations[OperationNodeKey.Of(stage, op)] = new OperationNode
            {
                StageCode = stage,
                OperationCode = op,
                RouteCode = ChildRoute,
                PathId = ChildPathId
            };
        }

        if (edges is not null)
        {
            foreach (var edge in edges)
            {
                var toKey = OperationNodeKey.Of(edge.To.Stage, edge.To.Op);
                if (!graph.Dependencies.TryGetValue(toKey, out var list))
                {
                    graph.Dependencies[toKey] = list = new List<DependencyEdge>();
                }

                list.Add(new DependencyEdge
                {
                    From = OperationNodeKey.Of(edge.From.Stage, edge.From.Op),
                    To = toKey,
                    DependencyType = "ES"
                });
            }
        }

        var path = RoutePathKey.Of(ChildRoute, ChildPathId);
        constraints.RoutingGraphs[825955] = new Dictionary<RoutePathKey, RoutingGraph>
        {
            [path] = graph
        };
        constraints.ChosenBatchRoutePaths[ChildBatch] = path;
        return constraints;
    }

    private static readonly (string Stage, string Op)[] SingleOp = { ("BJ_MACH", "J703") };

    private static DomainSolveRequest RequestWithChildLt(string? stage, decimal? hours,
        string matchLevel = "GLOBAL_STAGE_DEFAULT", bool isLeadTimeOnly = true)
        => Request(stage, hours, matchLevel, isLeadTimeOnly);

    /// <summary>链尾必要 Stage 有 LT=0（合法命中值）⇒ 应产出完成证据，时间 = 前段完工。</summary>
    [Fact]
    public void 链尾必要Stage有LT_产出完成证据()
    {
        var timeline = SharedSupplyLedger.BuildTimelineForDemand(
            RequestWithChildLt("CN_SURF", 0m), ChildTasks(), Child, Constraints(SingleOp));

        Assert.Contains(timeline, e =>
            e.SourceId.StartsWith("TASK:", StringComparison.Ordinal) && e.At == ChildDone);
    }

    /// <summary>没有该 Stage 的 LT 事实 ⇒ 不得产事件（缺 LT 不得作可消费时间）。</summary>
    [Fact]
    public void 链尾必要Stage无LT_不产事件()
    {
        var timeline = SharedSupplyLedger.BuildTimelineForDemand(
            RequestWithChildLt("CN_SURF", null), ChildTasks(), Child, Constraints(SingleOp));

        Assert.DoesNotContain(timeline, e => e.SourceId.StartsWith("TASK:", StringComparison.Ordinal));
    }

    /// <summary>
    /// **MISSING 不得当 LT 用**（0号位 v2.28 §一：「缺真实 LT 按**既有 STAGE_LEADTIME_MISSING** 及
    /// 原未排/未闭合治理；**未知不得作可消费时间**」）。
    ///
    /// <para>实测（`PeggingOrchestrator.cs:13416-13423`）：MISSING 行**带 `LeadTimeHours = 72`**
    /// （3 天兜底），不是 0。若链尾兜底不核 `MatchLevel`、直接读数值，就会把 72h **臆造时长**
    /// 当成真实 LT 用 —— 正是 0号位 2026-10-15 第九轮 §3.1「不使用 0 或 72h 臆造时间」禁止的；
    /// `StageTimingNodeBuilder.BuildCore:509` 对 MISSING 的既有处置是**不产段、不推游标**。</para>
    /// </summary>
    [Fact]
    public void 链尾必要Stage为MISSING_即使带72h也不产事件()
    {
        var timeline = SharedSupplyLedger.BuildTimelineForDemand(
            RequestWithChildLt("CN_SURF", 72m, "STAGE_LEADTIME_MISSING"),
            ChildTasks(), Child, Constraints(SingleOp));

        Assert.DoesNotContain(timeline, e => e.SourceId.StartsWith("TASK:", StringComparison.Ordinal));
    }

    /// <summary>
    /// 值域外/空 `MatchLevel` 同样不是合法命中（契约 4 值之外的脏层级也不得作提前期）。
    /// </summary>
    [Fact]
    public void 链尾必要Stage层级非法_不产事件()
    {
        var timeline = SharedSupplyLedger.BuildTimelineForDemand(
            RequestWithChildLt("CN_SURF", 40m, string.Empty),
            ChildTasks(), Child, Constraints(SingleOp));

        Assert.DoesNotContain(timeline, e => e.SourceId.StartsWith("TASK:", StringComparison.Ordinal));
    }

    /// <summary>
    /// **独立审查 2026-12-09 HIGH**：必要 Stage 无工序（fallback）时 `scoped` 含**全部 Stage** 的 Task，
    /// 只能发**一笔**供给。旧实现按 per-Stage 批键（`StageExecutionBatchDraftKey`）分组
    /// ⇒ BJ_MACH / BJ_SURF 各发一笔 ⇒ 供给按上游 Stage 数成倍放大，可让父件假通过。
    /// </summary>
    [Fact]
    public void 链尾兜底_多上游Stage_只发一笔供给()
    {
        var tasks = new List<FinalTaskDraft>
        {
            new()
            {
                FinalDraftId = "M", SourceDraftId = Child, MaterialId = 825955,
                StageCode = "BJ_MACH", OperationCode = "J703", RouteCode = "NC", PathId = 7,
                ExecutionBatchDraftKey = "EB|999726_7108|001",
                StageExecutionBatchDraftKey = "SEB|EB|999726_7108|001|BJ_MACH",
                PlannedStartTime = ChildDone.AddHours(-4), PlannedEndTime = ChildDone.AddHours(-2),
                Quantity = 100m
            },
            new()
            {
                FinalDraftId = "S", SourceDraftId = Child, MaterialId = 825955,
                StageCode = "BJ_SURF", OperationCode = "S101", RouteCode = "NC", PathId = 7,
                ExecutionBatchDraftKey = "EB|999726_7108|001",
                StageExecutionBatchDraftKey = "SEB|EB|999726_7108|001|BJ_SURF",
                PlannedStartTime = ChildDone.AddHours(-2), PlannedEndTime = ChildDone,
                Quantity = 100m
            }
        };

        var mach = ("BJ_MACH", "J703");
        var surf = ("BJ_SURF", "S101");
        var constraints = Constraints(new[] { mach, surf }, new[] { (mach, surf) });

        var timeline = SharedSupplyLedger.BuildTimelineForDemand(
            RequestWithChildLt("CN_SURF", 0m), tasks, Child, constraints);

        var taskEvents = timeline
            .Where(e => e.SourceId.StartsWith("TASK:", StringComparison.Ordinal))
            .ToList();

        Assert.Single(taskEvents);                 // 一批只发一笔（旧实现会发两笔）
        Assert.Equal(100m, taskEvents[0].Qty);
        Assert.Equal(ChildDone, taskEvents[0].At); // 取该批最晚完工
    }

    // ── 0号位 v2.29 §2.2 反例：证明不了就不发事件（不增 Supply、不猜）────────────────

    /// <summary>无图 ⇒ 证明不了必要 OP/DAG ⇒ 即使 LT 合法也不产事件。</summary>
    [Fact]
    public void 无路由图_纯LT不产事件()
    {
        var timeline = SharedSupplyLedger.BuildTimelineForDemand(
            RequestWithChildLt("CN_SURF", 0m), ChildTasks(), Child, Constraints());

        Assert.DoesNotContain(timeline, e => e.SourceId.StartsWith("TASK:", StringComparison.Ordinal));
    }

    /// <summary>必要 Stage 在真实链上**有工序**：那是「真必要 OP 没排」，不得用 LT 冒充完成。</summary>
    [Fact]
    public void 必要Stage在真实链上有工序_不得用LT冒充完成()
    {
        var graphOps = new[] { ("BJ_MACH", "J703"), ("CN_SURF", "S100") };

        var timeline = SharedSupplyLedger.BuildTimelineForDemand(
            RequestWithChildLt("CN_SURF", 0m), ChildTasks(), Child, Constraints(graphOps));

        Assert.DoesNotContain(timeline, e => e.SourceId.StartsWith("TASK:", StringComparison.Ordinal));
    }

    /// <summary>链上缺整道必要 OP（J704 无 Task）⇒ 前序不完整 ⇒ 不产事件。</summary>
    [Fact]
    public void 链上缺整道必要OP_不产事件()
    {
        var mach = ("BJ_MACH", "J703");
        var next = ("BJ_MACH", "J704");
        var constraints = Constraints(new[] { mach, next }, new[] { (mach, next) });

        var timeline = SharedSupplyLedger.BuildTimelineForDemand(
            RequestWithChildLt("CN_SURF", 0m), ChildTasks(), Child, constraints);

        Assert.DoesNotContain(timeline, e => e.SourceId.StartsWith("TASK:", StringComparison.Ordinal));
    }

    /// <summary>DAG 汇点不唯一（两条并行末端）⇒ 链尾身份不可证 ⇒ 不猜，不产事件。</summary>
    [Fact]
    public void 链尾不唯一_不产事件()
    {
        var tasks = new List<FinalTaskDraft>(ChildTasks());
        tasks.Add(new FinalTaskDraft
        {
            FinalDraftId = "S", SourceDraftId = Child, MaterialId = 825955,
            StageCode = "BJ_SURF", OperationCode = "S101", RouteCode = "NC", PathId = 7,
            ExecutionBatchDraftKey = ChildBatch,
            PlannedStartTime = ChildDone.AddHours(-2), PlannedEndTime = ChildDone, Quantity = 100m
        });

        // 有图但**无依赖边** ⇒ 两个工序都是汇点 ⇒ 链尾不唯一。
        var constraints = Constraints(new[] { ("BJ_MACH", "J703"), ("BJ_SURF", "S101") });

        var timeline = SharedSupplyLedger.BuildTimelineForDemand(
            RequestWithChildLt("CN_SURF", 0m), tasks, Child, constraints);

        Assert.DoesNotContain(timeline, e => e.SourceId.StartsWith("TASK:", StringComparison.Ordinal));
    }

    /// <summary>LT 事实不带 time-only 身份（`IsLeadTimeOnly=false`）⇒ 不是合法纯 LT 段 ⇒ 不产事件。</summary>
    [Fact]
    public void LT事实非timeOnly身份_不产事件()
    {
        var timeline = SharedSupplyLedger.BuildTimelineForDemand(
            RequestWithChildLt("CN_SURF", 0m, isLeadTimeOnly: false),
            ChildTasks(), Child, Constraints(SingleOp));

        Assert.DoesNotContain(timeline, e => e.SourceId.StartsWith("TASK:", StringComparison.Ordinal));
    }

    // ── 0号位 v2.29 §2.2：「TryAdvance 未解析后仅查链尾参数可能掩盖中间缺段」────────────

    /// <summary>
    /// 中间那一片（BJ_MID）LT **未解析** ⇒ 不得跳过它、只拿链尾 CN_SURF 的 LT 兜底
    /// （那会把中间等待时间整段抹掉 ⇒ 齐套时点算早）⇒ **不产事件**。
    /// </summary>
    [Fact]
    public void 中间缺段未解析_不得只算链尾()
    {
        var constraints = Constraints(SingleOp);
        constraints.RoutelessLeadStepsByDemand[Child] = new List<ConstraintContext.RoutelessLeadStep>
        {
            new("BJ_MACH", "CN_SURF", new List<ConstraintContext.RoutelessLeadLeg>
            {
                new("BJ_MID", 8m, LeadTimeResolved: false),   // 中间段：缺真实 LT
                new("CN_SURF", 0m, LeadTimeResolved: true)
            })
        };

        var timeline = SharedSupplyLedger.BuildTimelineForDemand(
            RequestWithChildLt("CN_SURF", 0m), ChildTasks(), Child, constraints);

        Assert.DoesNotContain(timeline, e => e.SourceId.StartsWith("TASK:", StringComparison.Ordinal));
    }

    /// <summary>对照：中间段已解析（LT=0 合法命中）⇒ 正常产事件，证明上面的闸不是「一律不发」。</summary>
    [Fact]
    public void 中间段已解析_正常产事件()
    {
        var constraints = Constraints(SingleOp);
        constraints.RoutelessLeadStepsByDemand[Child] = new List<ConstraintContext.RoutelessLeadStep>
        {
            new("BJ_MACH", "CN_SURF", new List<ConstraintContext.RoutelessLeadLeg>
            {
                new("BJ_MID", 0m, LeadTimeResolved: true),
                new("CN_SURF", 0m, LeadTimeResolved: true)
            })
        };

        var timeline = SharedSupplyLedger.BuildTimelineForDemand(
            RequestWithChildLt("CN_SURF", 0m), ChildTasks(), Child, constraints);

        Assert.Contains(timeline, e =>
            e.SourceId.StartsWith("TASK:", StringComparison.Ordinal) && e.At == ChildDone);
    }

    // ── 0号位 v2.29 §2.2「连续多个纯 LT」────────────────────────────────────

    private static List<DepartmentWorkWindow> FactoryWindows()
    {
        var windows = new List<DepartmentWorkWindow>();
        for (var d = 24; d <= 28; d++)
        {
            windows.Add(new DepartmentWorkWindow
            {
                FactoryId = 2,
                DepartmentId = null,
                Start = new DateTime(2026, 11, d, 8, 0, 0),
                End = new DateTime(2026, 11, d, 17, 0, 0)
            });
        }
        return windows;
    }

    private static DomainSolveRequest RequestWithTrailingLt(decimal midHours, bool midResolved)
        => Request("CN_SURF", 0m,
            workWindows: FactoryWindows(),
            extraLeadTime: new StageLeadTimeFact
            {
                MaterialId = 825955,
                StageCode = "BJ_MID",
                LeadTimeHours = midHours,
                MatchLevel = "GLOBAL_STAGE_DEFAULT",
                IsLeadTimeOnly = true
            });

    private static ConstraintContext TrailingConstraints(bool midResolved)
    {
        var constraints = Constraints(SingleOp);
        constraints.StageFactoryIdByDemandStage[Child] = new Dictionary<string, int>
        {
            ["BJ_MID"] = 2,
            ["CN_SURF"] = 2
        };
        constraints.RoutelessLeadStepsByDemand[Child] = new List<ConstraintContext.RoutelessLeadStep>
        {
            new("BJ_MACH", string.Empty, new List<ConstraintContext.RoutelessLeadLeg>
            {
                new("BJ_MID", 8m, LeadTimeResolved: midResolved),
                new("CN_SURF", 0m, LeadTimeResolved: true)
            })
        };
        return constraints;
    }

    /// <summary>
    /// 链尾有**两段**无 Routing（BJ_MID → CN_SURF）：两段等待都要加。
    /// 11-24 08:24 起算 8 工作小时（08:00–17:00 窗口）⇒ 11-24 16:24；
    /// 只算链尾一段会得出 08:24（算早）。
    /// </summary>
    [Fact]
    public void 链尾连续两个纯LT段_逐段推进()
    {
        var timeline = SharedSupplyLedger.BuildTimelineForDemand(
            RequestWithTrailingLt(8m, midResolved: true),
            ChildTasks(), Child, TrailingConstraints(midResolved: true));

        var ev = Assert.Single(timeline, e => e.SourceId.StartsWith("TASK:", StringComparison.Ordinal));
        Assert.Equal(new DateTime(2026, 11, 24, 16, 24, 1), ev.At);   // ChildDone(08:24:01) + 8 工作小时
    }

    /// <summary>链尾两段里有一段缺 LT ⇒ 不得跳过它只算最后一段，一并不产事件。</summary>
    [Fact]
    public void 链尾连续段中某段缺LT_不产事件()
    {
        var timeline = SharedSupplyLedger.BuildTimelineForDemand(
            RequestWithTrailingLt(8m, midResolved: false),
            ChildTasks(), Child, TrailingConstraints(midResolved: false));

        Assert.DoesNotContain(timeline, e => e.SourceId.StartsWith("TASK:", StringComparison.Ordinal));
    }

    /// <summary>签名/语义护栏：不传 constraints ⇒ 行为与改前逐字一致（零回归）。</summary>
    [Fact]
    public void 不传约束_仍不产事件()
    {
        var timeline = SharedSupplyLedger.BuildTimelineForDemand(
            RequestWithChildLt("CN_SURF", 0m), ChildTasks(), Child);

        Assert.DoesNotContain(timeline, e => e.SourceId.StartsWith("TASK:", StringComparison.Ordinal));
    }
}
