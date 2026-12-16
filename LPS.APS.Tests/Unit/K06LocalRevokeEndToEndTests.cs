using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **2026-12-16 硬闸局部撤销端到端反例（1号位 自建，不改他人测试）。**
///
/// <para>0号位 要求：「真实 U 局部处理须保护共享、锁、批、资源占用、全部账及父祖依赖，
/// **复核无误才可继续，否则保持 FAILED**」。本类直接驱动
/// <c>PhaseFiveCompression.ValidateHardResultForTest</c>（0号位 P0-04 时建的既有入口），
/// 用**手工构造的真实供给不足**证明：违例父件被局部撤销并计真实 U，
/// **其余独立合法需求不受影响**；锁定命中则保持 FAILED。</para>
///
/// <para>纯内存夹具，不连库、不跑 Solver、不落盘。</para>
/// </summary>
public sealed class K06LocalRevokeEndToEndTests
{
    private static readonly DateTime Day = new(2027, 1, 10, 8, 0, 0);
    private const string Child = "C";
    private const string Parent = "P";
    private const string Indep = "Q";

    private static FinalTaskDraft T(string id, string src, int mat, decimal qty, string stage, string op, long? lockId = null, int startHour = 1)
        => new()
        {
            ExecutionLockId = lockId,
            FinalDraftId = id, SourceDraftId = src, MaterialId = mat, FactoryId = 1,
            StageCode = stage, OperationCode = op, RouteCode = "R", PathId = 1,
            Quantity = qty, PlannedProcessQty = qty, UOM = "PCS",
            PlannedStartTime = Day.AddHours(startHour), PlannedEndTime = Day.AddHours(startHour + 1)
        };

    private static FinalTaskPeggingDraft Dep(string up, string down, int upMat, int downMat, decimal qty)
        => new()
        {
            UpstreamFinalDraftId = up, DownstreamFinalDraftId = down,
            UpstreamMaterialId = upMat, DownstreamMaterialId = downMat,
            Quantity = qty, UOM = "PCS", InheritedPriority = 0, DependencyType = "ES", LagTime = 0m
        };

    /// <summary>
    /// 子件 C 只有 472 库存，父件 P 需要 944 ⇒ **真实不足**（非精度残差）。
    /// 另有一条与 P/C 完全无关的独立需求 Q。
    /// </summary>
    private static (DomainSolveRequest Req, ConstraintContext Ctx,
        List<FinalTaskDraft> Tasks, List<AllocationTaskShare> Shares,
        List<FinalTaskPeggingDraft> Deps) Fixture(bool lockParent)
    {
        var req = new DomainSolveRequest
        {
            PlanningStart = Day,
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new() { LogicalDemandKey = Child, DemandKey = "O_C", AllocationSequence = 10, MaterialId = 100, DemandSequence = 10, NetOutputQty = 472m },
                new() { LogicalDemandKey = Parent, DemandKey = "O_P", AllocationSequence = 11, MaterialId = 200, DemandSequence = 11, NetOutputQty = 1416m },
                new() { LogicalDemandKey = Indep, DemandKey = "O_Q", AllocationSequence = 12, MaterialId = 300, DemandSequence = 12, NetOutputQty = 10m }
            },
            AllocationLineage = new List<AllocationLineage>
            {
                new() { AllocationSequence = 10, DemandKey = "O_C", SupplyType = "INVENTORY", Quantity = 472m, AvailableTime = null },
                new() { AllocationSequence = 12, DemandKey = "O_Q", SupplyType = "INVENTORY", Quantity = 10m, AvailableTime = null }
            }
        };

        var ctx = new ConstraintContext();
        ctx.CrossMaterialParentToChildren[Parent] = new List<string> { Child };
        ctx.CrossMaterialEdges[(Parent, Child)] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = Parent, ChildKey = Child, RequiredQty = 1416m, LagMinutes = 0m }
        };

        // 四账：账上记着 P 已消费 944（库存 472 + 上游自产 472），
        //   但本边必要 1416 ⇒ 真实不足。**四账为空时 SupplyLedgerIndex 无该子件条目，
        //   逐来源分类路径根本不进，knownInsufficient 永远为空**（夹具前一版就栽在这）。
        ctx.SharedSupplyCommittedByEdge[(Parent, Child)] = 944m;
        ctx.SharedSupplyCommittedByParentSource[(Parent, Child, "LINEAGE:10")] = 472m;
        ctx.SharedSupplyCommittedByParentSource[(Parent, Child, "TASK:#UP")] = 472m;
        ctx.SharedSupplyConsumedBySource[(Child, "LINEAGE:10")] = 472m;
        ctx.SharedSupplyConsumedBySource[(Child, "TASK:#UP")] = 472m;
        ctx.SharedSupplyConsumedQty[Child] = 944m;

        var up = T("UP", Child, 100, 472m, "CN_MACH", "J101");
        var down = T("DOWN", Parent, 200, 1416m, "CN_ASSY", "M102", lockParent ? 777L : null, startHour: 5);
        var ind = T("IND", Indep, 300, 10m, "CN_ASSY", "M201");

        var tasks = new List<FinalTaskDraft> { up, down, ind };
        var shares = new List<AllocationTaskShare>
        {
            new() { FinalDraftId = "UP", AllocationSequence = 10, ComponentQty = 472m },
            new() { FinalDraftId = "DOWN", AllocationSequence = 11, ComponentQty = 1416m },
            new() { FinalDraftId = "IND", AllocationSequence = 12, ComponentQty = 10m }
        };
        var deps = new List<FinalTaskPeggingDraft> { Dep("UP", "DOWN", 100, 200, 1416m) };

        return (req, ctx, tasks, shares, deps);
    }

    private static (bool Ok, string Err, List<FinalTaskDraft> Tasks) Run(bool lockParent)
    {
        var (req, ctx, tasks, shares, deps) = Fixture(lockParent);
        var (ok, err) = PhaseFiveCompression.ValidateHardResultForTest(
            tasks, shares, deps, req, ctx,
            new HashSet<string>(StringComparer.Ordinal),
            new Dictionary<string, List<(string DemandKey, decimal ShareQty)>>(StringComparer.Ordinal));
        return (ok, err, tasks);
    }

    /// <summary>
    /// **核心**：真实不足（944 需 / 472 可供）不得整域作废 ——
    /// 违例父件 P 的 Task 被局部撤销，**独立需求 Q 与子件 C 的 Task 必须存活**。
    /// </summary>
    [Fact]
    public void 真实不足_只撤违例父件_独立需求存活()
    {
        var (ok, err, tasks) = Run(lockParent: false);

        Assert.DoesNotContain(tasks, t => t.SourceDraftId == Parent);
        Assert.Contains(tasks, t => t.SourceDraftId == Indep);
        Assert.Contains(tasks, t => t.SourceDraftId == Child);
        Assert.True(ok, $"局部撤销后应可继续，实际 err={err}");
    }

    /// <summary>**锁定保护**：违例父件命中锁定 Task ⇒ 不得撤销，保持 FAILED。</summary>
    [Fact]
    public void 违例父件被锁定_保持FAILED不撤销()
    {
        var (ok, _, tasks) = Run(lockParent: true);

        Assert.False(ok, "锁定 Task 不得被局部撤销，必须保持 FAILED");
        Assert.Contains(tasks, t => t.SourceDraftId == Parent);
    }

    /// <summary>
    /// **父祖级联**：祖父 G 依赖被撤父件 P 的产出。P 被局部撤销后，
    /// 指向 P 的依赖必须一并清除，**不得留下悬空依赖**（0号位：保护父祖依赖）。
    /// </summary>
    [Fact]
    public void 父祖级联_被撤父件的依赖不得悬空()
    {
        var (req, ctx, tasks, shares, deps) = Fixture(lockParent: false);

        // 追加祖父 G：消费 P 的产出
        req = new DomainSolveRequest
        {
            PlanningStart = req.PlanningStart,
            AllocationLineage = req.AllocationLineage.Concat(new[]
            {
                new AllocationLineage
                {
                    AllocationSequence = 13, DemandKey = "O_G", SupplyType = "INVENTORY",
                    Quantity = 5m, AvailableTime = null
                }
            }).ToList(),
            LogicalProductionDemands = req.LogicalProductionDemands.Concat(new[]
            {
                new LogicalProductionDemand
                {
                    LogicalDemandKey = "G", DemandKey = "O_G", AllocationSequence = 13,
                    MaterialId = 400, DemandSequence = 13, NetOutputQty = 5m
                }
            }).ToList()
        };
        tasks.Add(T("GRAND", "G", 400, 5m, "CN_ASSY", "M301", null, startHour: 9));
        shares.Add(new AllocationTaskShare { FinalDraftId = "GRAND", AllocationSequence = 13, ComponentQty = 5m });
        deps.Add(Dep("DOWN", "GRAND", 200, 400, 5m));

        PhaseFiveCompression.ValidateHardResultForTest(
            tasks, shares, deps, req, ctx,
            new HashSet<string>(StringComparer.Ordinal),
            new Dictionary<string, List<(string DemandKey, decimal ShareQty)>>(StringComparer.Ordinal));

        var alive = new HashSet<string>(tasks.Select(t => t.FinalDraftId), StringComparer.Ordinal);
        Assert.DoesNotContain("DOWN", alive);
        // 任何残留依赖的两端都必须仍存活，不得悬空
        Assert.All(deps, d =>
        {
            Assert.Contains(d.UpstreamFinalDraftId, alive);
            Assert.Contains(d.DownstreamFinalDraftId, alive);
        });
    }

    // ══════════════════════════════════════════════════════════
    // 0号位 r15099 裁决 v1.2 §2.1：父祖真实依赖闭包，不是删除悬空边
    //   P 依赖 C、G 依赖 P；P 撤销后仅删 P→G 的边不能证明 G 仍有供给。
    //   失供且无合法替代的父祖须纳入受影响闭包（计真实 U），不能只删边留 G 声称产出。
    // ══════════════════════════════════════════════════════════

    /// <summary>
    /// C→P→G 真实必需链夹具：C 供 472 &lt; P 必要 1416 ⇒ P 真实不足被撤；
    /// G 消费 P 产出 5（四账真实消费、无其它替代来源）⇒ P 撤后 G 失供。
    /// 另给 G 真实消费四账与 MaterialRequirementLinks，独立 Q 不受牵连。
    /// </summary>
    private static (DomainSolveRequest Req, ConstraintContext Ctx,
        List<FinalTaskDraft> Tasks, List<AllocationTaskShare> Shares,
        List<FinalTaskPeggingDraft> Deps) AncestorFixture()
    {
        var (req, ctx, tasks, shares, deps) = Fixture(lockParent: false);

        // 追加祖父 G（消费 P 的产出）。
        req = new DomainSolveRequest
        {
            PlanningStart = req.PlanningStart,
            AllocationLineage = req.AllocationLineage,
            LogicalProductionDemands = req.LogicalProductionDemands.Concat(new[]
            {
                new LogicalProductionDemand
                {
                    LogicalDemandKey = "G", DemandKey = "O_G", AllocationSequence = 13,
                    MaterialId = 400, DemandSequence = 13, NetOutputQty = 5m
                }
            }).ToList(),
            MaterialRequirementLinks = new List<MaterialRequirementLink>
            {
                new() { ConsumerLogicalDemandKey = Parent, ProducerLogicalDemandKey = Child },
                new() { ConsumerLogicalDemandKey = "G", ProducerLogicalDemandKey = Parent }
            }
        };

        // G→P 真实必需边 + 四账真实消费（G 已消费 P 产出 5）。
        ctx.CrossMaterialParentToChildren["G"] = new List<string> { Parent };
        ctx.CrossMaterialEdges[(Parent, Child)] = ctx.CrossMaterialEdges[(Parent, Child)];
        ctx.CrossMaterialEdges[("G", Parent)] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = "G", ChildKey = Parent, RequiredQty = 5m, LagMinutes = 0m }
        };
        ctx.SharedSupplyCommittedByEdge[("G", Parent)] = 5m;
        ctx.SharedSupplyCommittedByParentSource[("G", Parent, "TASK:#DOWN")] = 5m;
        ctx.SharedSupplyConsumedBySource[(Parent, "TASK:#DOWN")] = 5m;
        ctx.SharedSupplyConsumedQty[Parent] = 5m;

        tasks.Add(T("GRAND", "G", 400, 5m, "CN_ASSY", "M301", null, startHour: 9));
        shares.Add(new AllocationTaskShare { FinalDraftId = "GRAND", AllocationSequence = 13, ComponentQty = 5m });
        deps.Add(Dep("DOWN", "GRAND", 200, 400, 5m));
        return (req, ctx, tasks, shares, deps);
    }

    /// <summary>
    /// **§2.1 核心（改前必红）**：P 因真实缺料被撤后，失供且无替代的祖父 G
    /// **必须一并进闭包**（Task 被剔、计真实 U），不能只删 P→G 边、留 G 声称产出。
    /// 独立 Q 与子件 C 存活；无悬空依赖。
    /// </summary>
    [Fact]
    public void 父祖失供无替代_须进闭包计U_非仅删悬空边()
    {
        var (req, ctx, tasks, shares, deps) = AncestorFixture();

        var (ok, err, materialU) = PhaseFiveCompression.ValidateHardResultForTestWithMaterialU(
            tasks, shares, deps, req, ctx,
            new HashSet<string>(StringComparer.Ordinal),
            new Dictionary<string, List<(string DemandKey, decimal ShareQty)>>(StringComparer.Ordinal));

        // P 被撤。
        Assert.DoesNotContain(tasks, t => t.SourceDraftId == Parent);
        // 独立 Q 与子件 C 不受牵连。
        Assert.Contains(tasks, t => t.SourceDraftId == Indep);
        Assert.Contains(tasks, t => t.SourceDraftId == Child);
        // ★ G 失供无替代 ⇒ 必须进闭包（Task 被剔），不能只删边留 G。
        Assert.DoesNotContain(tasks, t => t.SourceDraftId == "G");
        // G 计真实 U（净 5，存活份额 0 ⇒ U5）。
        var gU = materialU.Where(u => u.DraftId == "G").Sum(u => u.UnscheduledQty);
        Assert.True(gU == 5m, $"G 失供应计真实 U5，实际 {gU}。err={err}");
        // 无悬空依赖。
        var alive = new HashSet<string>(tasks.Select(t => t.FinalDraftId), StringComparer.Ordinal);
        Assert.All(deps, d =>
        {
            Assert.Contains(d.UpstreamFinalDraftId, alive);
            Assert.Contains(d.DownstreamFinalDraftId, alive);
        });
    }

    // ══════════════════════════════════════════════════════════
    // 0号位 f7bf0904 共同版收口函 §2.1-A / §2.3 行①②：假替代供给不得保留失供父祖。
    //   旧 HasProvablySufficientAlternative 按 G 自身 DemandKey 取 AllocationLineage 直接 Sum(Quantity)≥净量
    //   就保留 G —— G 自身 NEW_REQUIREMENT/库存/晚到采购/别物料库存都被当成「替代」，
    //   不核**必要子件物料**（P 产出的 200）的真实合法足量及时来源。
    //   裁决：「不要因为任何父件自己的库存/需求量就放过其生产 Task 的必需物料」。
    //   ⇒ 下列假替代例**改前必红**（旧实现误保留 G），改后 G 真实失供进闭包计 U。
    //   原「父祖有足量合法替代供给_须保留不误撤」拿 O_G 库存 5 当替代、未证同边/时点/来源账，
    //   经 0号位 判定为**无效例**，就地修正为假替代须撤（本段第一例）。
    // ══════════════════════════════════════════════════════════

    /// <summary>
    /// **§2.3 行①（假替代·G 自身库存，改前必红）**：G 自身 O_G 库存 5（物料 400，G 的产出）**不是**
    /// 所缺必要子件 P 物料 200 的替代。P 撤后 G 真实失供 ⇒ 必须进闭包（Task 被剔、计真实 U5），
    /// 不得靠 G 自身订单血缘总量误保留。独立 Q 与子件 C 存活；G 的四账对称扣回闭合。
    /// </summary>
    [Fact]
    public void 假替代_G自身库存5_不认替代_G真实失供U()
    {
        var (req, ctx, tasks, shares, deps) = AncestorFixture();

        // G 自身产出物料 400 的库存 5（期初可用）——与所缺 P 物料 200 无关，不是合法替代。
        req = new DomainSolveRequest
        {
            PlanningStart = req.PlanningStart,
            LogicalProductionDemands = req.LogicalProductionDemands,
            MaterialRequirementLinks = req.MaterialRequirementLinks,
            AllocationLineage = req.AllocationLineage.Concat(new[]
            {
                new AllocationLineage
                {
                    AllocationSequence = 13, DemandKey = "O_G", MaterialId = 400,
                    SupplyType = "INVENTORY", Quantity = 5m, AvailableTime = null
                }
            }).ToList()
        };

        var (ok, err, materialU) = PhaseFiveCompression.ValidateHardResultForTestWithMaterialU(
            tasks, shares, deps, req, ctx,
            new HashSet<string>(StringComparer.Ordinal),
            new Dictionary<string, List<(string DemandKey, decimal ShareQty)>>(StringComparer.Ordinal));

        // P 仍被撤（真实缺料）。
        Assert.DoesNotContain(tasks, t => t.SourceDraftId == Parent);
        // ★ G 自身库存不是必要子件物料的替代 ⇒ G 真实失供，必须进闭包（不得误保留）。
        Assert.DoesNotContain(tasks, t => t.SourceDraftId == "G");
        var gU = materialU.Where(u => u.DraftId == "G").Sum(u => u.UnscheduledQty);
        Assert.True(gU == 5m, $"G 失供应计真实 U5，实际 {gU}。err={err}");
        // 独立 Q 与子件 C 存活；局部隔离后可继续。
        Assert.Contains(tasks, t => t.SourceDraftId == Indep);
        Assert.Contains(tasks, t => t.SourceDraftId == Child);
        Assert.True(ok, $"假替代不认、G 局部撤销后应可继续，实际 err={err}");
        // G 的四账对称扣回闭合（G 被撤 ⇒ 其消费 P 的份额清空）。
        Assert.False(ctx.SharedSupplyCommittedByEdge.ContainsKey(("G", Parent)));
        Assert.False(ctx.SharedSupplyConsumedQty.ContainsKey(Parent));
    }

    /// <summary>
    /// **§2.3 行①（假替代·G 自身 NEW_REQUIREMENT，改前必红）**：NEW_REQUIREMENT 是需求自身生产占位
    /// （BuildTimeline L166 明确非物料供给），G 自身 NEW_REQUIREMENT 5 更不构成 P 物料 200 的替代。
    /// P 撤后 G 真实失供 ⇒ 进闭包计 U5。证旧实现连 NEW_REQUIREMENT 都当替代的洞已封。
    /// </summary>
    [Fact]
    public void 假替代_G自身NEW_REQUIREMENT5_不认替代_G真实失供U()
    {
        var (req, ctx, tasks, shares, deps) = AncestorFixture();

        req = new DomainSolveRequest
        {
            PlanningStart = req.PlanningStart,
            LogicalProductionDemands = req.LogicalProductionDemands,
            MaterialRequirementLinks = req.MaterialRequirementLinks,
            AllocationLineage = req.AllocationLineage.Concat(new[]
            {
                new AllocationLineage
                {
                    AllocationSequence = 13, DemandKey = "O_G", MaterialId = 400,
                    SupplyType = "NEW_REQUIREMENT", Quantity = 5m, AvailableTime = Day.AddDays(20)
                }
            }).ToList()
        };

        var (ok, err, materialU) = PhaseFiveCompression.ValidateHardResultForTestWithMaterialU(
            tasks, shares, deps, req, ctx,
            new HashSet<string>(StringComparer.Ordinal),
            new Dictionary<string, List<(string DemandKey, decimal ShareQty)>>(StringComparer.Ordinal));

        Assert.DoesNotContain(tasks, t => t.SourceDraftId == Parent);
        Assert.DoesNotContain(tasks, t => t.SourceDraftId == "G");
        var gU = materialU.Where(u => u.DraftId == "G").Sum(u => u.UnscheduledQty);
        Assert.True(gU == 5m, $"NEW_REQUIREMENT 非物料供给，G 失供应计真实 U5，实际 {gU}。err={err}");
        Assert.Contains(tasks, t => t.SourceDraftId == Indep);
        Assert.Contains(tasks, t => t.SourceDraftId == Child);
        Assert.True(ok, $"假替代不认、G 局部撤销后应可继续，实际 err={err}");
    }

    /// <summary>
    /// **§2.3 行②（真替代·同必要边合法足量及时真实来源）**：G 消费被撤 P 的产出，但 P 物料 200
    /// **另有真实库存 5（期初可用、量足、G 的真实足迹归属其上、来源存活闭合）** ⇒ P 的生产 Task 撤后
    /// G 仍齐套，**必须保留 G、不得误撤**，且四账闭合、不计 U。
    /// 与假替代例对照：替代判据认的是**必要子件物料的真实来源**，不是 G 自身订单血缘总量。
    /// </summary>
    [Fact]
    public void 真替代_P物料库存合法足量及时_G保留账闭合()
    {
        var (req, ctx, tasks, shares, deps) = AncestorFixture();

        // P 物料 200 的真实库存 5（期初可用），来源键 LINEAGE:11（P 的 AllocationSequence=11）。
        req = new DomainSolveRequest
        {
            PlanningStart = req.PlanningStart,
            LogicalProductionDemands = req.LogicalProductionDemands,
            MaterialRequirementLinks = req.MaterialRequirementLinks,
            AllocationLineage = req.AllocationLineage.Concat(new[]
            {
                new AllocationLineage
                {
                    AllocationSequence = 11, DemandKey = "O_P", MaterialId = 200,
                    SupplyType = "INVENTORY", Quantity = 5m, AvailableTime = null
                }
            }).ToList()
        };

        // G 的真实消费足迹归属到 P 的库存来源 LINEAGE:11（存活），而非被撤的 TASK:#DOWN。
        ctx.SharedSupplyCommittedByParentSource.Remove(("G", Parent, "TASK:#DOWN"));
        ctx.SharedSupplyCommittedByParentSource[("G", Parent, "LINEAGE:11")] = 5m;
        ctx.SharedSupplyConsumedBySource.Remove((Parent, "TASK:#DOWN"));
        ctx.SharedSupplyConsumedBySource[(Parent, "LINEAGE:11")] = 5m;
        ctx.SharedSupplyConsumedQty[Parent] = 5m;

        var (ok, err, materialU) = PhaseFiveCompression.ValidateHardResultForTestWithMaterialU(
            tasks, shares, deps, req, ctx,
            new HashSet<string>(StringComparer.Ordinal),
            new Dictionary<string, List<(string DemandKey, decimal ShareQty)>>(StringComparer.Ordinal));

        // P 的生产 Task 仍被撤（P 消费 C 真实缺料）。
        Assert.DoesNotContain(tasks, t => t.SourceDraftId == Parent);
        // ★ G 有同必要边真实合法足量及时来源 ⇒ 保留，不误撤、不计 U。
        Assert.Contains(tasks, t => t.SourceDraftId == "G");
        Assert.DoesNotContain(materialU, u => u.DraftId == "G");
        Assert.True(ok, $"真替代 G 保留后应可继续，实际 err={err}");
        // 独立 Q 与子件 C 存活。
        Assert.Contains(tasks, t => t.SourceDraftId == Indep);
        Assert.Contains(tasks, t => t.SourceDraftId == Child);
        // 四账闭合：G 消费 P 库存 5 的份额/来源/总量对称保留，来源存活。
        Assert.Equal(5m, ctx.SharedSupplyCommittedByEdge[("G", Parent)]);
        Assert.Equal(5m, ctx.SharedSupplyCommittedByParentSource[("G", Parent, "LINEAGE:11")]);
        Assert.Equal(5m, ctx.SharedSupplyConsumedBySource[(Parent, "LINEAGE:11")]);
        Assert.Equal(5m, ctx.SharedSupplyConsumedQty[Parent]);
    }

    /// <summary>
    /// **§2.3 行②（真替代·多父逐父辨明，改前必红）**：P 有两个消费父件 G、H。P 物料 200 有真实库存 5
    /// （LINEAGE:11，期初可用）。G 的真实足迹归属库存 LINEAGE:11（存活）；H 的足迹归属 P 的生产 TASK:#DOWN。
    /// P 因消费 C 缺料被撤 ⇒ 生产 TASK:#DOWN 消失 ⇒ 子件级账本错位（H 足迹失效）使 (G,P)/(H,P) 同被 flag。
    /// 替代判据须**逐父**按真实足迹辨明：G 库存来源存活足量及时 ⇒ **保留 G**；H 足迹失效 ⇒ 撤 H 计 U5。
    /// 旧实现按 G 自身订单血缘（G 无自身血缘）⇒ 误判 G 无替代 ⇒ **连 G 一起误撤**（改前必红）。
    /// 本例钉住新判据 TRUE 路径（真实替代可证 ⇒ 保留），且只撤真正失供的 H，不连坐。
    /// </summary>
    [Fact]
    public void 真替代_多父_G库存来源存活保留_H生产来源失效撤_逐父辨明()
    {
        var (req, ctx, tasks, shares, deps) = AncestorFixture();

        // P 物料 200 真实库存 5（LINEAGE:11）；追加父件 H（物料 500，净 5，消费 P 5）。
        req = new DomainSolveRequest
        {
            PlanningStart = req.PlanningStart,
            LogicalProductionDemands = req.LogicalProductionDemands.Concat(new[]
            {
                new LogicalProductionDemand
                {
                    LogicalDemandKey = "H", DemandKey = "O_H", AllocationSequence = 14,
                    MaterialId = 500, DemandSequence = 14, NetOutputQty = 5m
                }
            }).ToList(),
            MaterialRequirementLinks = req.MaterialRequirementLinks.Concat(new[]
            {
                new MaterialRequirementLink { ConsumerLogicalDemandKey = "H", ProducerLogicalDemandKey = Parent }
            }).ToList(),
            AllocationLineage = req.AllocationLineage.Concat(new[]
            {
                new AllocationLineage
                {
                    AllocationSequence = 11, DemandKey = "O_P", MaterialId = 200,
                    SupplyType = "INVENTORY", Quantity = 5m, AvailableTime = null
                }
            }).ToList()
        };

        // G 足迹改归属 P 库存 LINEAGE:11（存活）；H 足迹归属 P 生产 TASK:#DOWN（撤后失效）。
        ctx.SharedSupplyCommittedByParentSource.Remove(("G", Parent, "TASK:#DOWN"));
        ctx.SharedSupplyCommittedByParentSource[("G", Parent, "LINEAGE:11")] = 5m;
        ctx.SharedSupplyConsumedBySource.Remove((Parent, "TASK:#DOWN"));
        ctx.SharedSupplyConsumedBySource[(Parent, "LINEAGE:11")] = 5m;

        ctx.CrossMaterialParentToChildren["H"] = new List<string> { Parent };
        ctx.CrossMaterialEdges[("H", Parent)] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = "H", ChildKey = Parent, RequiredQty = 5m, LagMinutes = 0m }
        };
        ctx.SharedSupplyCommittedByEdge[("H", Parent)] = 5m;
        ctx.SharedSupplyCommittedByParentSource[("H", Parent, "TASK:#DOWN")] = 5m;
        ctx.SharedSupplyConsumedBySource[(Parent, "TASK:#DOWN")] = 5m;
        ctx.SharedSupplyConsumedQty[Parent] = 10m;   // G5（库存）+ H5（生产）

        tasks.Add(T("HTASK", "H", 500, 5m, "CN_ASSY", "M401", null, startHour: 9));
        shares.Add(new AllocationTaskShare { FinalDraftId = "HTASK", AllocationSequence = 14, ComponentQty = 5m });
        deps.Add(Dep("DOWN", "HTASK", 200, 500, 5m));

        var (ok, err, materialU) = PhaseFiveCompression.ValidateHardResultForTestWithMaterialU(
            tasks, shares, deps, req, ctx,
            new HashSet<string>(StringComparer.Ordinal),
            new Dictionary<string, List<(string DemandKey, decimal ShareQty)>>(StringComparer.Ordinal));

        // P 生产 Task 被撤。
        Assert.DoesNotContain(tasks, t => t.SourceDraftId == Parent);
        // ★ G 库存来源存活足量及时 ⇒ 保留、不计 U（旧实现误撤 G）。
        Assert.Contains(tasks, t => t.SourceDraftId == "G");
        Assert.DoesNotContain(materialU, u => u.DraftId == "G");
        // H 生产来源失效 ⇒ 撤、计真实 U5。
        Assert.DoesNotContain(tasks, t => t.SourceDraftId == "H");
        var hU = materialU.Where(u => u.DraftId == "H").Sum(u => u.UnscheduledQty);
        Assert.True(hU == 5m, $"H 失供应计真实 U5，实际 {hU}。err={err}");
        // 独立 Q 与子件 C 存活；局部隔离后可继续。
        Assert.Contains(tasks, t => t.SourceDraftId == Indep);
        Assert.Contains(tasks, t => t.SourceDraftId == Child);
        Assert.True(ok, $"逐父辨明后应可继续，实际 err={err}");
        // G 四账闭合（库存来源存活）；H 账已撤。
        Assert.Equal(5m, ctx.SharedSupplyCommittedByEdge[("G", Parent)]);
        Assert.Equal(5m, ctx.SharedSupplyCommittedByParentSource[("G", Parent, "LINEAGE:11")]);
        Assert.Equal(5m, ctx.SharedSupplyConsumedBySource[(Parent, "LINEAGE:11")]);
        Assert.Equal(5m, ctx.SharedSupplyConsumedQty[Parent]);
        Assert.False(ctx.SharedSupplyCommittedByEdge.ContainsKey(("H", Parent)));
    }

    // ══════════════════════════════════════════════════════════
    // 0号位 f7bf0904 共同版收口函 §2.1-B / §2.3 行③：DEPORD 与 K06 须共用同一安全闭包。
    //   DEPORD 分支只撤一次违例下游、删相关边、用旧 ready/旧落定量复核 timing，无父祖迭代。
    //   若 P 因 DEPORD 被撤且 G 实际依赖 P，仅删 P→G 边不能证明 G 仍有供给 ⇒ G 失供须进闭包计真实 U，
    //   不能留 G 声称产出。下例**改前必红**（旧实现只删边留 G）。
    // ══════════════════════════════════════════════════════════

    /// <summary>
    /// **§2.3 行③（DEPORD 父祖闭包，改前必红）**：C 自产 100（无库存），P 消费 C 80（足量），
    /// 但 P 早于 C 齐套时点 ⇒ DEPORD 撤 P；G 消费 P 5（P 存活时足量、G 合法排在 P 后）。
    /// P 撤后 G 真实失供 ⇒ 须复用同一闭包把 G 纳入（Task 被剔、计真实 U5），不能只删 P→G 边留 G。
    /// 独立 Q 与子件 C 存活；无悬空依赖。
    /// </summary>
    [Fact]
    public void DEPORD撤P_G依赖P失供_须进闭包计U_非仅删边留G()
    {
        var req = new DomainSolveRequest
        {
            PlanningStart = Day,
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new() { LogicalDemandKey = Child, DemandKey = "O_C", AllocationSequence = 10, MaterialId = 100, DemandSequence = 10, NetOutputQty = 100m },
                new() { LogicalDemandKey = Parent, DemandKey = "O_P", AllocationSequence = 11, MaterialId = 200, DemandSequence = 11, NetOutputQty = 80m },
                new() { LogicalDemandKey = "G", DemandKey = "O_G", AllocationSequence = 13, MaterialId = 400, DemandSequence = 13, NetOutputQty = 5m },
                new() { LogicalDemandKey = Indep, DemandKey = "O_Q", AllocationSequence = 12, MaterialId = 300, DemandSequence = 12, NetOutputQty = 10m }
            },
            AllocationLineage = new List<AllocationLineage>
            {
                new() { AllocationSequence = 12, DemandKey = "O_Q", SupplyType = "INVENTORY", Quantity = 10m, AvailableTime = null }
            },
            MaterialRequirementLinks = new List<MaterialRequirementLink>
            {
                new() { ConsumerLogicalDemandKey = Parent, ProducerLogicalDemandKey = Child },
                new() { ConsumerLogicalDemandKey = "G", ProducerLogicalDemandKey = Parent }
            }
        };
        var ctx = new ConstraintContext();
        ctx.CrossMaterialParentToChildren[Parent] = new List<string> { Child };
        ctx.CrossMaterialParentToChildren["G"] = new List<string> { Parent };
        ctx.CrossMaterialEdges[(Parent, Child)] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = Parent, ChildKey = Child, RequiredQty = 80m, LagMinutes = 0m }
        };
        ctx.CrossMaterialEdges[("G", Parent)] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = "G", ChildKey = Parent, RequiredQty = 5m, LagMinutes = 0m }
        };
        // 四账：P 消费 C 80（C 自产 100 足量）；G 消费 P 5（P 产出 80 足量）⇒ K06 先跑时两边均足量、不触发。
        ctx.SharedSupplyCommittedByEdge[(Parent, Child)] = 80m;
        ctx.SharedSupplyCommittedByParentSource[(Parent, Child, "TASK:#UP")] = 80m;
        ctx.SharedSupplyConsumedBySource[(Child, "TASK:#UP")] = 80m;
        ctx.SharedSupplyConsumedQty[Child] = 80m;
        ctx.SharedSupplyCommittedByEdge[("G", Parent)] = 5m;
        ctx.SharedSupplyCommittedByParentSource[("G", Parent, "TASK:#DOWN")] = 5m;
        ctx.SharedSupplyConsumedBySource[(Parent, "TASK:#DOWN")] = 5m;
        ctx.SharedSupplyConsumedQty[Parent] = 5m;

        var up = T("UP", Child, 100, 100m, "CN_MACH", "J101", null, startHour: 1);      // C 完工 hour2
        var down = T("DOWN", Parent, 200, 80m, "CN_ASSY", "M102", null, startHour: 0);  // P 早于 C 齐套 ⇒ DEPORD
        var grand = T("GRAND", "G", 400, 5m, "CN_ASSY", "M301", null, startHour: 9);    // G 合法排在 P 后
        var ind = T("IND", Indep, 300, 10m, "CN_ASSY", "M201");
        var tasks = new List<FinalTaskDraft> { up, down, grand, ind };
        var shares = new List<AllocationTaskShare>
        {
            new() { FinalDraftId = "UP", AllocationSequence = 10, ComponentQty = 100m },
            new() { FinalDraftId = "DOWN", AllocationSequence = 11, ComponentQty = 80m },
            new() { FinalDraftId = "GRAND", AllocationSequence = 13, ComponentQty = 5m },
            new() { FinalDraftId = "IND", AllocationSequence = 12, ComponentQty = 10m }
        };
        var deps = new List<FinalTaskPeggingDraft> { Dep("UP", "DOWN", 100, 200, 80m), Dep("DOWN", "GRAND", 200, 400, 5m) };

        var (ok, err, materialU) = PhaseFiveCompression.ValidateHardResultForTestWithMaterialU(
            tasks, shares, deps, req, ctx,
            new HashSet<string>(StringComparer.Ordinal),
            new Dictionary<string, List<(string DemandKey, decimal ShareQty)>>(StringComparer.Ordinal));

        // P 因 DEPORD 被撤。
        Assert.DoesNotContain(tasks, t => t.SourceDraftId == Parent);
        // ★ G 依赖被撤的 P ⇒ 失供，须进闭包（Task 被剔、计真实 U5），不能只删 P→G 边留 G 声称产出。
        Assert.DoesNotContain(tasks, t => t.SourceDraftId == "G");
        var gU = materialU.Where(u => u.DraftId == "G").Sum(u => u.UnscheduledQty);
        Assert.True(gU == 5m, $"G 失供应计真实 U5，实际 {gU}。err={err}");
        // 独立 Q 与子件 C 存活；无悬空依赖。
        Assert.Contains(tasks, t => t.SourceDraftId == Indep);
        Assert.Contains(tasks, t => t.SourceDraftId == Child);
        var alive = new HashSet<string>(tasks.Select(t => t.FinalDraftId), StringComparer.Ordinal);
        Assert.All(deps, d =>
        {
            Assert.Contains(d.UpstreamFinalDraftId, alive);
            Assert.Contains(d.DownstreamFinalDraftId, alive);
        });
    }

    // ══════════════════════════════════════════════════════════
    // 0号位 r15099 裁决 v1.2 §2.3：错账不得借删除/clamp 吞掉
    //   扣回来源账须先证明细真实存在、各维对称、剩余非负、容量不超；
    //   缺键或负差不得静默 Remove/clamp 放行，无法安全撤销 ⇒ 保持 FAILED。
    // ══════════════════════════════════════════════════════════

    /// <summary>
    /// **§2.3 账安全守卫**：来源账不对称（committed 记 P 消费 LINEAGE:10=472，consumed 侧仅 100）⇒
    /// 必须保持 FAILED，不得静默放行。实测此场景在**撤销前**即被硬闸（LedgerMismatch）拦下，
    /// 故本例守卫「不对称账 ⇒ FAILED」这一结果不变量。
    /// ⚠ 尚未打到 `RevokeSharedSupplyForParents` 的 `left&lt;=0 即 Remove` 吞账路径本身——
    /// 那需「多父合并扣减超量、且初始硬闸未拦」的场景，鉴别例待构造（见记忆续接点），本例不宣称已覆盖该路径。
    /// </summary>
    [Fact]
    public void 来源账不足以对称扣回_不得吞错账_保持FAILED()
    {
        var (req, ctx, tasks, shares, deps) = Fixture(lockParent: false);
        // 制造不对称：consumed 侧 LINEAGE:10 只有 100，但 committed 记 P 消费 472。
        ctx.SharedSupplyConsumedBySource[(Child, "LINEAGE:10")] = 100m;

        var (ok, err, _) = PhaseFiveCompression.ValidateHardResultForTestWithMaterialU(
            tasks, shares, deps, req, ctx,
            new HashSet<string>(StringComparer.Ordinal),
            new Dictionary<string, List<(string DemandKey, decimal ShareQty)>>(StringComparer.Ordinal));

        Assert.False(ok, $"来源账不足以对称扣回（负差）不得借 Remove 吞错账静默放行，应保持 FAILED。err={err}");
    }

    // ══════════════════════════════════════════════════════════
    // 0号位 r15099 裁决 v1.2 §2.2：已有 U 记录时仍须补本次撤销量（增量不丢不重）
    //   需求 Q100，原合法 S60/U40，本次撤销 S60 后必须 S0/U100（新增 60），
    //   不是仍 U40，也不是再补 100 形成 140。
    // ══════════════════════════════════════════════════════════

    /// <summary>
    /// 部分落定夹具：P 净 100，子件 C 仅供 60 ⇒ P 合法落 S60、预存 U40。
    /// 真实缺料（边必要 100 &gt; 已消费 60）触发对 P 的局部撤销。
    /// </summary>
    private static (DomainSolveRequest Req, ConstraintContext Ctx,
        List<FinalTaskDraft> Tasks, List<AllocationTaskShare> Shares,
        List<FinalTaskPeggingDraft> Deps) PartialFixture(decimal scheduledShare = 60m)
    {
        var req = new DomainSolveRequest
        {
            PlanningStart = Day,
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new() { LogicalDemandKey = Child, DemandKey = "O_C", AllocationSequence = 10, MaterialId = 100, DemandSequence = 10, NetOutputQty = 50m },
                new() { LogicalDemandKey = Parent, DemandKey = "O_P", AllocationSequence = 11, MaterialId = 200, DemandSequence = 11, NetOutputQty = 100m },
                new() { LogicalDemandKey = Indep, DemandKey = "O_Q", AllocationSequence = 12, MaterialId = 300, DemandSequence = 12, NetOutputQty = 10m }
            },
            AllocationLineage = new List<AllocationLineage>
            {
                new() { AllocationSequence = 10, DemandKey = "O_C", SupplyType = "INVENTORY", Quantity = 50m, AvailableTime = null },
                new() { AllocationSequence = 12, DemandKey = "O_Q", SupplyType = "INVENTORY", Quantity = 10m, AvailableTime = null }
            }
        };
        var ctx = new ConstraintContext();
        ctx.CrossMaterialParentToChildren[Parent] = new List<string> { Child };
        ctx.CrossMaterialEdges[(Parent, Child)] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = Parent, ChildKey = Child, RequiredQty = 100m, LagMinutes = 0m }
        };
        // 四账：P 已消费 50（C 全部库存）；P 已落份额 60/净 100 ⇒ 折算边必要 60 > C 可供 50 ⇒ 真实不足。
        ctx.SharedSupplyCommittedByEdge[(Parent, Child)] = 50m;
        ctx.SharedSupplyCommittedByParentSource[(Parent, Child, "LINEAGE:10")] = 50m;
        ctx.SharedSupplyConsumedBySource[(Child, "LINEAGE:10")] = 50m;
        ctx.SharedSupplyConsumedQty[Child] = 50m;

        var up = T("UP", Child, 100, 50m, "CN_MACH", "J101");
        var down = T("DOWN", Parent, 200, scheduledShare, "CN_ASSY", "M102", null, startHour: 5);
        var ind = T("IND", Indep, 300, 10m, "CN_ASSY", "M201");
        var tasks = new List<FinalTaskDraft> { up, down, ind };
        var shares = new List<AllocationTaskShare>
        {
            new() { FinalDraftId = "UP", AllocationSequence = 10, ComponentQty = 50m },
            new() { FinalDraftId = "DOWN", AllocationSequence = 11, ComponentQty = scheduledShare },
            new() { FinalDraftId = "IND", AllocationSequence = 12, ComponentQty = 10m }
        };
        var deps = new List<FinalTaskPeggingDraft> { Dep("UP", "DOWN", 100, 200, 100m) };
        return (req, ctx, tasks, shares, deps);
    }

    /// <summary>
    /// **§2.2 核心（改前必红）**：P 已有预存 U40，本次撤销其合法 S60 后，
    /// 最终 U 必须 = 100（预存 40 ＋ 本次增量 60），不得停在 40、也不得变 140。
    /// </summary>
    [Fact]
    public void 已有U记录_撤销后须补增量_最终U100不丢不重()
    {
        var (req, ctx, tasks, shares, deps) = PartialFixture();
        var preExistingU = new List<UnscheduledTaskResult>
        {
            new() { DraftId = Parent, Reason = "PHASE2_PARTIAL", UnscheduledQty = 40m }
        };

        var (ok, err, materialU) = PhaseFiveCompression.ValidateHardResultForTestWithMaterialU(
            tasks, shares, deps, req, ctx,
            new HashSet<string>(StringComparer.Ordinal),
            new Dictionary<string, List<(string DemandKey, decimal ShareQty)>>(StringComparer.Ordinal),
            unscheduledTasks: preExistingU);

        // 撤销确实发生：P 的 Task 被剔、独立 Q 与子件 C 存活。
        Assert.DoesNotContain(tasks, t => t.SourceDraftId == Parent);
        Assert.Contains(tasks, t => t.SourceDraftId == Indep);

        // 最终 U = 预存 40 + 本次新增（应 60）= 100。
        var addedU = materialU.Where(u => u.DraftId == Parent).Sum(u => u.UnscheduledQty);
        var finalU = 40m + addedU;
        Assert.True(finalU == 100m,
            $"§2.2 增量丢失或重复：预存40 + 本次新增{addedU} = {finalU}，应为 100（撤 S60 后 S0/U100）。err={err}");
    }

    // ══════════════════════════════════════════════════════════
    // 0号位 r15099 裁决 v1.2 §2.5 矩阵第3行：Q100/S60/U40 **部分撤销变体**
    //   增量 = 最终缺口(净−撤销后存活份额) − 已报U；≤0 不追加 ⇒ 不丢不重。
    //   基本例（S60/预存U40⇒增量60⇒总U100）已在上方钉住。下列变体改不同合法 S/U  split
    //   （保持初始 ΣShare+ΣU==ΣNet=100 闭合，否则 check#1 先 FAILED 撤销不触发），
    //   K06 整需求撤销后存活份额0 ⇒ 最终缺口恒100 ⇒ 增量=100−预存U=被撤份额：
    //   S100/U0⇒增量100、S80/U20⇒增量80、S70/U30⇒增量70。证增量随 S/U split 自适应、不硬编码60、不丢。
    //   ⚠ scheduledShare 须 > C 可供50 才触发已知不足（必要量按落定份额比例缩放，S≤50⇒足量不违例不撤销）。
    //   「正确部分S/U」（部分存活）由合批拆分 Case A（合批锚点被撤_合法成员须拆分保留）覆盖；
    //   「不重」由 helper `increment<=0 不追加` 守卫＋基本例总U恒100（非140/200）钉住。
    // ══════════════════════════════════════════════════════════

    /// <summary>
    /// **变体①（S100/U0，无预存U）**：原合法 S100/U0，撤 S100 后最终缺口100、已报0 ⇒
    /// 增量必须 = 100（不是基本例的 60）⇒ 总 U100。证增量随已报U自适应，不硬编码。
    /// </summary>
    [Fact]
    public void 部分撤销变体_S100无预存U_增量等于全缺口100()
    {
        var (req, ctx, tasks, shares, deps) = PartialFixture(scheduledShare: 100m);

        var (ok, err, materialU) = PhaseFiveCompression.ValidateHardResultForTestWithMaterialU(
            tasks, shares, deps, req, ctx,
            new HashSet<string>(StringComparer.Ordinal),
            new Dictionary<string, List<(string DemandKey, decimal ShareQty)>>(StringComparer.Ordinal));

        Assert.DoesNotContain(tasks, t => t.SourceDraftId == Parent);
        Assert.Contains(tasks, t => t.SourceDraftId == Indep);
        var addedU = materialU.Where(u => u.DraftId == Parent).Sum(u => u.UnscheduledQty);
        Assert.True(addedU == 100m,
            $"S100/U0 撤销后增量应=全缺口100（净100−存活0−已报0），实际 {addedU}。err={err}");
    }

    /// <summary>
    /// **变体②（S80/预存U20）**：原合法 S80/U20（80+20=100 闭合），撤 S80 后最终缺口100、已报20 ⇒
    /// 增量 = 80 ⇒ 总 U100（20+80）。证增量 = 缺口−已报 对任意合法 split 成立（不丢不重）。
    /// </summary>
    [Fact]
    public void 部分撤销变体_S80预存U20_增量80_总U100()
    {
        var (req, ctx, tasks, shares, deps) = PartialFixture(scheduledShare: 80m);
        var preExistingU = new List<UnscheduledTaskResult>
        {
            new() { DraftId = Parent, Reason = "PHASE2_PARTIAL", UnscheduledQty = 20m }
        };

        var (ok, err, materialU) = PhaseFiveCompression.ValidateHardResultForTestWithMaterialU(
            tasks, shares, deps, req, ctx,
            new HashSet<string>(StringComparer.Ordinal),
            new Dictionary<string, List<(string DemandKey, decimal ShareQty)>>(StringComparer.Ordinal),
            unscheduledTasks: preExistingU);

        Assert.DoesNotContain(tasks, t => t.SourceDraftId == Parent);
        Assert.Contains(tasks, t => t.SourceDraftId == Indep);
        var addedU = materialU.Where(u => u.DraftId == Parent).Sum(u => u.UnscheduledQty);
        var finalU = 20m + addedU;
        Assert.True(finalU == 100m,
            $"S80/预存20：20 + 本次增量{addedU} = {finalU}，应为100（增量80，不丢不重）。err={err}");
    }

    /// <summary>
    /// **变体③（S70/预存U30）**：原合法 S70/U30（70+30=100 闭合），撤 S70 后最终缺口100、已报30 ⇒
    /// 增量 = 70 ⇒ 总 U100（30+70）。证增量随被撤份额自适应（70≠60≠80≠100），不丢不重。
    /// ⚠ scheduledShare 须 &gt; C 可供50 才触发已知不足（必要量按落定份额比例缩放，S≤50 ⇒ 足量不违例）。
    /// </summary>
    [Fact]
    public void 部分撤销变体_S70预存U30_增量70_总U100()
    {
        var (req, ctx, tasks, shares, deps) = PartialFixture(scheduledShare: 70m);
        var preExistingU = new List<UnscheduledTaskResult>
        {
            new() { DraftId = Parent, Reason = "PHASE2_PARTIAL", UnscheduledQty = 30m }
        };

        var (ok, err, materialU) = PhaseFiveCompression.ValidateHardResultForTestWithMaterialU(
            tasks, shares, deps, req, ctx,
            new HashSet<string>(StringComparer.Ordinal),
            new Dictionary<string, List<(string DemandKey, decimal ShareQty)>>(StringComparer.Ordinal),
            unscheduledTasks: preExistingU);

        Assert.DoesNotContain(tasks, t => t.SourceDraftId == Parent);
        Assert.Contains(tasks, t => t.SourceDraftId == Indep);
        var addedU = materialU.Where(u => u.DraftId == Parent).Sum(u => u.UnscheduledQty);
        var finalU = 30m + addedU;
        Assert.True(finalU == 100m,
            $"S70/预存30：30 + 本次增量{addedU} = {finalU}，应为100（增量70，不丢不重）。err={err}");
    }

    /// <summary>
    /// **复核不过 ⇒ 保持 FAILED**：两条违例边，其中一条父件被锁定不可撤。
    /// 局部撤销只能处理可撤的那条，复核仍有违例 ⇒ **不得借局部隔离强行发布**。
    /// </summary>
    [Fact]
    public void 复核仍有违例_保持FAILED不强行发布()
    {
        var (req, ctx, tasks, shares, deps) = Fixture(lockParent: false);

        // 第二条违例边：父件 P2 依赖子件 C2，账记消费 944、必要 1416，且 P2 被锁定。
        req = new DomainSolveRequest
        {
            PlanningStart = req.PlanningStart,
            AllocationLineage = req.AllocationLineage.Concat(new[]
            {
                new AllocationLineage
                {
                    AllocationSequence = 20, DemandKey = "O_C2", SupplyType = "INVENTORY",
                    Quantity = 472m, AvailableTime = null
                }
            }).ToList(),
            LogicalProductionDemands = req.LogicalProductionDemands.Concat(new[]
            {
                new LogicalProductionDemand
                {
                    LogicalDemandKey = "C2", DemandKey = "O_C2", AllocationSequence = 20,
                    MaterialId = 500, DemandSequence = 20, NetOutputQty = 472m
                },
                new LogicalProductionDemand
                {
                    LogicalDemandKey = "P2", DemandKey = "O_P2", AllocationSequence = 21,
                    MaterialId = 600, DemandSequence = 21, NetOutputQty = 1416m
                }
            }).ToList()
        };
        ctx.CrossMaterialParentToChildren["P2"] = new List<string> { "C2" };
        ctx.CrossMaterialEdges[("P2", "C2")] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = "P2", ChildKey = "C2", RequiredQty = 1416m, LagMinutes = 0m }
        };
        ctx.SharedSupplyCommittedByEdge[("P2", "C2")] = 944m;
        ctx.SharedSupplyCommittedByParentSource[("P2", "C2", "LINEAGE:20")] = 472m;
        ctx.SharedSupplyCommittedByParentSource[("P2", "C2", "TASK:#UP2")] = 472m;
        ctx.SharedSupplyConsumedBySource[("C2", "LINEAGE:20")] = 472m;
        ctx.SharedSupplyConsumedBySource[("C2", "TASK:#UP2")] = 472m;
        ctx.SharedSupplyConsumedQty["C2"] = 944m;

        tasks.Add(T("UP2", "C2", 500, 472m, "CN_MACH", "J201"));
        tasks.Add(T("DOWN2", "P2", 600, 1416m, "CN_ASSY", "M401", 888L, startHour: 5));
        shares.Add(new AllocationTaskShare { FinalDraftId = "UP2", AllocationSequence = 20, ComponentQty = 472m });
        shares.Add(new AllocationTaskShare { FinalDraftId = "DOWN2", AllocationSequence = 21, ComponentQty = 1416m });
        deps.Add(Dep("UP2", "DOWN2", 500, 600, 1416m));

        var res = PhaseFiveCompression.ValidateHardResultForTest(
            tasks, shares, deps, req, ctx,
            new HashSet<string>(StringComparer.Ordinal),
            new Dictionary<string, List<(string DemandKey, decimal ShareQty)>>(StringComparer.Ordinal));

        Assert.False(res.IsValid, "仍有不可撤的违例边时必须保持 FAILED，不得强行发布");
        Assert.Contains(tasks, t => t.SourceDraftId == "P2");
    }

    /// <summary>
    /// **占用与 Setup 随 Task 撤销**：P5 无独立占用表，占用窗由
    /// PlannedStart − SetupTime 到 PlannedEnd 推导，Setup 亦为 Task 字段。
    /// 故删 Task 即删其占用；**存活 Task 的占用窗不得被改动**（不得引入新重叠）。
    /// 本例钉住该事实，防止误以为存在「占用未同步」的缺口。
    /// </summary>
    [Fact]
    public void 撤销后存活Task的占用窗与Setup不被改动()
    {
        var (req, ctx, tasks, shares, deps) = Fixture(lockParent: false);
        var ind = tasks.First(t => t.SourceDraftId == Indep);
        var (s0, e0, setup0) = (ind.PlannedStartTime, ind.PlannedEndTime, ind.SetupTime);
        var child = tasks.First(t => t.SourceDraftId == Child);
        var (cs0, ce0, csetup0) = (child.PlannedStartTime, child.PlannedEndTime, child.SetupTime);

        var (ok, err, _) = Run(lockParent: false);
        Assert.True(ok, err);

        // 重新取存活对象（Run 内用的是同构夹具，此处直接校验同一夹具经校验后的状态）
        PhaseFiveCompression.ValidateHardResultForTest(
            tasks, shares, deps, req, ctx,
            new HashSet<string>(StringComparer.Ordinal),
            new Dictionary<string, List<(string DemandKey, decimal ShareQty)>>(StringComparer.Ordinal));

        Assert.DoesNotContain(tasks, t => t.SourceDraftId == Parent);
        Assert.Equal(s0, ind.PlannedStartTime);
        Assert.Equal(e0, ind.PlannedEndTime);
        Assert.Equal(setup0, ind.SetupTime);
        Assert.Equal(cs0, child.PlannedStartTime);
        Assert.Equal(ce0, child.PlannedEndTime);
        Assert.Equal(csetup0, child.SetupTime);
    }

    /// <summary>
    /// **共享合批成员**（0号位 v1.9 H2）：存活 Task 的合批登记里若含被撤需求的贡献，
    /// 必须一并剔除；被撤 Task 自身的合批登记整条移除。否则该需求虽撤，
    /// 其量仍被当作合批成员参与闭合 ⇒ 虚增已排、U 对不上。
    /// </summary>
    [Fact]
    public void 撤销须清理共享合批成员()
    {
        var (req, ctx, tasks, shares, deps) = Fixture(lockParent: false);
        var merge = new Dictionary<string, List<(string DemandKey, decimal ShareQty)>>(StringComparer.Ordinal)
        {
            ["DOWN"] = new() { (Parent, 944m) },
            ["IND"] = new() { (Indep, 10m), (Parent, 5m) }
        };

        PhaseFiveCompression.ValidateHardResultForTest(
            tasks, shares, deps, req, ctx,
            new HashSet<string>(StringComparer.Ordinal), merge);

        Assert.False(merge.ContainsKey("DOWN"), "被撤 Task 的合批登记应整条移除");
        Assert.True(merge.ContainsKey("IND"), "存活 Task 的登记应保留");
        Assert.DoesNotContain(merge["IND"], c => c.DemandKey == Parent);
        Assert.Contains(merge["IND"], c => c.DemandKey == Indep);
    }

    /// <summary>
    /// **缺 TaskDependency 但有真实账**（0号位 v1.9 H2）：
    /// 依赖行缺失不等于未消费；四账已记真实消费时仍须判违例并局部隔离，
    /// 不得因缺依赖行而静默放行。
    /// </summary>
    [Fact]
    public void 缺依赖行但四账有真实消费_仍须隔离()
    {
        var (req, ctx, tasks, shares, deps) = Fixture(lockParent: false);
        deps.Clear();   // 依赖行缺失，四账仍有 P 消费 944 的真实足迹

        var (ok, err) = PhaseFiveCompression.ValidateHardResultForTest(
            tasks, shares, deps, req, ctx,
            new HashSet<string>(StringComparer.Ordinal),
            new Dictionary<string, List<(string DemandKey, decimal ShareQty)>>(StringComparer.Ordinal));

        Assert.DoesNotContain(tasks, t => t.SourceDraftId == Parent);
        Assert.Contains(tasks, t => t.SourceDraftId == Indep);
    }

    /// <summary>
    /// **H1×H2 交叉**（0号位 v1.9：H2 要在 H1 未修好的固定反例中也证明可安全保存合法独立结果）：
    /// 用真实不足触发 H2，断言独立合法需求 Q 与子件 C 均存活，
    /// 即 H2 的隔离能力不依赖 H1 是否已修。
    /// </summary>
    [Fact]
    public void H2隔离不依赖H1_独立合法结果仍保留()
    {
        var (ok, err, tasks) = Run(lockParent: false);
        Assert.True(ok, err);
        Assert.Contains(tasks, t => t.SourceDraftId == Indep);
        Assert.Contains(tasks, t => t.SourceDraftId == Child);
        Assert.DoesNotContain(tasks, t => t.SourceDraftId == Parent);
    }

    /// <summary>
    /// **DEPORD + 独立合法件**（0号位 v1.9 H2 点名）：
    /// 下游早于上游齐套时点 ⇒ DEPORD 违例；应局部隔离该链，
    /// **独立合法需求 Q 不得被连坐作废**。
    /// </summary>
    [Fact]
    public void DEPORD违例_独立合法件不得连坐()
    {
        var (req, ctx, tasks, shares, deps) = Fixture(lockParent: false);
        // 把下游提前到上游结束之前，制造 DEPORD；四账清空以排除已知不足干扰。
        var idx = tasks.FindIndex(t => t.FinalDraftId == "DOWN");
        tasks[idx] = T("DOWN", Parent, 200, 1416m, "CN_ASSY", "M102", null, startHour: 0);
        ctx.SharedSupplyCommittedByEdge.Clear();
        ctx.SharedSupplyCommittedByParentSource.Clear();
        ctx.SharedSupplyConsumedBySource.Clear();
        ctx.SharedSupplyConsumedQty.Clear();

        var (ok, err) = PhaseFiveCompression.ValidateHardResultForTest(
            tasks, shares, deps, req, ctx,
            new HashSet<string>(StringComparer.Ordinal),
            new Dictionary<string, List<(string DemandKey, decimal ShareQty)>>(StringComparer.Ordinal));

        Assert.Contains(tasks, t => t.SourceDraftId == Indep);
        // 仅断言「IND 还在」是假通过：整域 FAILED 时什么都没删，IND 自然还在。
        // 必须同时要求「该链被局部隔离且整体可发布」，才算证明不连坐。
        Assert.True(ok, $"DEPORD 应局部隔离而非整域作废，实际 err={err}");
        Assert.DoesNotContain(tasks, t => t.SourceDraftId == Parent);
    }

    /// <summary>
    /// **§2.3 共享合批物理量（改前必红）**：合批 Task 锚点 A（净 60）＋成员 B（净 40，并入 A 的 Task）。
    /// B 消费 C 真实不足（需 80 / 供 50）被局部撤销。存活合批 Task **必须按 B 的真实份额减量**：
    /// Quantity 100→60、PlannedProcessQty 同比缩、B 的份额（seq14）移除、B 计真实 U40；
    /// 锚点 A 与子件 C 保留。旧实现只清 mergeLineage ⇒ Task 仍 100、B 份额仍在、B 漏计 U（凭空多产）。
    /// </summary>
    [Fact]
    public void 合批成员被撤_存活Task须减物理量与ATS_被撤成员计U()
    {
        var req = new DomainSolveRequest
        {
            PlanningStart = Day,
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new() { LogicalDemandKey = "C", DemandKey = "O_C", AllocationSequence = 10, MaterialId = 100, DemandSequence = 10, NetOutputQty = 50m },
                new() { LogicalDemandKey = "A", DemandKey = "O_A", AllocationSequence = 11, MaterialId = 200, DemandSequence = 11, NetOutputQty = 60m },
                new() { LogicalDemandKey = "B", DemandKey = "O_B", AllocationSequence = 14, MaterialId = 200, DemandSequence = 14, NetOutputQty = 40m }
            },
            AllocationLineage = new List<AllocationLineage>
            {
                new() { AllocationSequence = 10, DemandKey = "O_C", SupplyType = "INVENTORY", Quantity = 50m, AvailableTime = null },
                new() { AllocationSequence = 11, DemandKey = "O_A", SupplyType = "INVENTORY", Quantity = 60m, AvailableTime = null }
            }
        };

        var ctx = new ConstraintContext();
        ctx.CrossMaterialParentToChildren["B"] = new List<string> { "C" };
        ctx.CrossMaterialEdges[("B", "C")] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = "B", ChildKey = "C", RequiredQty = 80m, LagMinutes = 0m }
        };
        // 四账：B 已消费 C=50，但本边必要 80 ⇒ 真实不足。
        ctx.SharedSupplyCommittedByEdge[("B", "C")] = 50m;
        ctx.SharedSupplyCommittedByParentSource[("B", "C", "LINEAGE:10")] = 50m;
        ctx.SharedSupplyConsumedBySource[("C", "LINEAGE:10")] = 50m;
        ctx.SharedSupplyConsumedQty["C"] = 50m;

        var up = T("UP", "C", 100, 50m, "CN_MACH", "J101");
        // 合批 Task：锚点 A，Quantity=100（A60+B40），B 经 mergeLineage 并入。
        var merged = T("MERGED", "A", 200, 100m, "CN_ASSY", "M102", startHour: 5);
        var tasks = new List<FinalTaskDraft> { up, merged };
        var shares = new List<AllocationTaskShare>
        {
            new() { FinalDraftId = "UP", AllocationSequence = 10, ComponentQty = 50m },
            new() { FinalDraftId = "MERGED", AllocationSequence = 11, ComponentQty = 60m },
            new() { FinalDraftId = "MERGED", AllocationSequence = 14, ComponentQty = 40m }
        };
        var deps = new List<FinalTaskPeggingDraft> { Dep("UP", "MERGED", 100, 200, 80m) };
        var mergeLineage = new Dictionary<string, List<(string DemandKey, decimal ShareQty)>>(StringComparer.Ordinal)
        {
            ["MERGED"] = new List<(string, decimal)> { ("B", 40m) }
        };

        var (ok, err, materialU) = PhaseFiveCompression.ValidateHardResultForTestWithMaterialU(
            tasks, shares, deps, req, ctx,
            new HashSet<string>(StringComparer.Ordinal), mergeLineage);

        Assert.True(ok, $"合批成员局部撤销后应可继续，实际 err={err}");
        // 存活合批 Task（锚点 A）保留，但物理量须减到 A 的净 60。
        var survived = Assert.Single(tasks, t => t.FinalDraftId == "MERGED");
        Assert.Equal(60m, survived.Quantity);
        Assert.Equal(60m, survived.PlannedProcessQty);
        // B 的份额（seq14）须从存活 Task 移除；A 的份额（seq11=60）保留。
        Assert.DoesNotContain(shares, s => s.FinalDraftId == "MERGED" && s.AllocationSequence == 14);
        Assert.Contains(shares, s => s.FinalDraftId == "MERGED" && s.AllocationSequence == 11 && s.ComponentQty == 60m);
        // B 计真实 U40（净 40、存活份额 0）。
        var bU = materialU.Where(u => u.DraftId == "B").Sum(u => u.UnscheduledQty);
        Assert.True(bU == 40m, $"被撤合批成员 B 应计真实 U40，实际 {bU}。err={err}");
        // 锚点 A 合法保留、不计 U；子件 C 存活。
        Assert.DoesNotContain(materialU, u => u.DraftId == "A");
        Assert.Contains(tasks, t => t.SourceDraftId == "C");
        // 血缘已清（B 贡献剔除后空键删）。
        Assert.False(mergeLineage.ContainsKey("MERGED"));
    }

    /// <summary>
    /// **§2.3 Case A（改前必红）**：合批 Task 锚点 A（净 60）＋合法成员 B（净 40，并入 A 的 Task）。
    /// **锚点 A** 消费 C 真实不足（需 80 / 供 50）被局部撤销，B 不消费 C（合法独立成员）。
    /// 旧实现按 SourceDraftId 命中整 Task RemoveAll ⇒ **合法成员 B 被连坐撤销**（B 份额一并删、B 漏计产出）。
    /// 裁决「能安全拆分时保留合法成员」：须拆分——锚点重指派到存活成员 B、按锚点残差份额减量
    /// （Quantity 100→40）、只移 A 的份额（seq11）、保留 B 份额（seq14=40）、A 计真实 U60、B 不计 U。
    /// 无消费依赖行：按四账真实消费足迹（CommittedByEdge&gt;0）收 A（v1.9 H2「缺依赖行但有真实账」 sanctioned）。
    /// </summary>
    [Fact]
    public void 合批锚点被撤_合法成员须拆分保留_重指派锚点减物理量_锚点计U()
    {
        var req = new DomainSolveRequest
        {
            PlanningStart = Day,
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new() { LogicalDemandKey = "C", DemandKey = "O_C", AllocationSequence = 10, MaterialId = 100, DemandSequence = 10, NetOutputQty = 50m },
                new() { LogicalDemandKey = "A", DemandKey = "O_A", AllocationSequence = 11, MaterialId = 200, DemandSequence = 11, NetOutputQty = 60m },
                new() { LogicalDemandKey = "B", DemandKey = "O_B", AllocationSequence = 14, MaterialId = 200, DemandSequence = 14, NetOutputQty = 40m }
            },
            AllocationLineage = new List<AllocationLineage>
            {
                new() { AllocationSequence = 10, DemandKey = "O_C", SupplyType = "INVENTORY", Quantity = 50m, AvailableTime = null }
            }
        };

        var ctx = new ConstraintContext();
        ctx.CrossMaterialParentToChildren["A"] = new List<string> { "C" };
        ctx.CrossMaterialEdges[("A", "C")] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = "A", ChildKey = "C", RequiredQty = 80m, LagMinutes = 0m }
        };
        // 四账：A 已消费 C=50，但本边必要 80 ⇒ 真实不足。B 不消费 C（合法独立成员）。
        ctx.SharedSupplyCommittedByEdge[("A", "C")] = 50m;
        ctx.SharedSupplyCommittedByParentSource[("A", "C", "LINEAGE:10")] = 50m;
        ctx.SharedSupplyConsumedBySource[("C", "LINEAGE:10")] = 50m;
        ctx.SharedSupplyConsumedQty["C"] = 50m;

        var up = T("UP", "C", 100, 50m, "CN_MACH", "J101");
        // 合批 Task：锚点 A（被撤），Quantity=100（A60+B40），B 经 mergeLineage 并入。
        var merged = T("MERGED", "A", 200, 100m, "CN_ASSY", "M102", startHour: 5);
        var tasks = new List<FinalTaskDraft> { up, merged };
        var shares = new List<AllocationTaskShare>
        {
            new() { FinalDraftId = "UP", AllocationSequence = 10, ComponentQty = 50m },
            new() { FinalDraftId = "MERGED", AllocationSequence = 11, ComponentQty = 60m },
            new() { FinalDraftId = "MERGED", AllocationSequence = 14, ComponentQty = 40m }
        };
        // 无消费依赖行：按四账真实消费足迹收 A（隔离拆分逻辑与依赖清理）。
        var deps = new List<FinalTaskPeggingDraft>();
        var mergeLineage = new Dictionary<string, List<(string DemandKey, decimal ShareQty)>>(StringComparer.Ordinal)
        {
            ["MERGED"] = new List<(string, decimal)> { ("B", 40m) }
        };

        var (ok, err, materialU) = PhaseFiveCompression.ValidateHardResultForTestWithMaterialU(
            tasks, shares, deps, req, ctx,
            new HashSet<string>(StringComparer.Ordinal), mergeLineage);

        Assert.True(ok, $"合批锚点局部撤销拆分后应可继续，实际 err={err}");
        // 存活合批 Task 保留，锚点重指派到合法成员 B、物理量减到 B 的净 40。
        var survived = Assert.Single(tasks, t => t.FinalDraftId == "MERGED");
        Assert.Equal("B", survived.SourceDraftId);
        Assert.Equal(40m, survived.Quantity);
        Assert.Equal(40m, survived.PlannedProcessQty);
        // A 的份额（seq11）须移除；B 的份额（seq14=40）保留。
        Assert.DoesNotContain(shares, s => s.FinalDraftId == "MERGED" && s.AllocationSequence == 11);
        Assert.Contains(shares, s => s.FinalDraftId == "MERGED" && s.AllocationSequence == 14 && s.ComponentQty == 40m);
        // A 计真实 U60（净 60、存活份额 0）。
        var aU = materialU.Where(u => u.DraftId == "A").Sum(u => u.UnscheduledQty);
        Assert.True(aU == 60m, $"被撤合批锚点 A 应计真实 U60，实际 {aU}。err={err}");
        // 合法成员 B 保留、不计 U；子件 C 存活。
        Assert.DoesNotContain(materialU, u => u.DraftId == "B");
        Assert.Contains(tasks, t => t.SourceDraftId == "C");
        // 血缘：B 成为新锚点（隐式残差）⇒ 成员列表空键删。
        Assert.False(mergeLineage.ContainsKey("MERGED"));
    }

    /// <summary>
    /// **0号位 r15099 裁决 v1.2 §2.4（上半）：撤销后复验的「完整受影响范围等价」证明。**
    ///
    /// <para>裁决原文：「撤销后……重建剩余真实必要量、来源时间线及依赖、ATS和终态→重新执行全部硬约束
    /// （**或证明等价的完整受影响范围**，含此前已通过的校验）……不得以……旧计算缓存……替代复验」。
    /// 又 §2.5：「对尚属静态风险的分支先用真实函数证明，错则最小修，**原实现正确不改**」。</para>
    ///
    /// <para>本例用**真实函数**证明：对干净对称撤销，存活消费父件 D 的硬校验判定与「撤销后全新重算」一致 ——
    /// 即旧 <c>ledgerReadyForValidation</c> 缓存对存活件不构成误判，复验的受影响范围完整等价。
    /// 机理：齐套时点按**本父件真实足迹**求（<c>TryComputeParentOwnReach</c>），D 的足迹与子件 C 的时间线
    /// 都不因 P 的对称撤销而变 ⇒ D 的 ready 时点稳定；四账对称扣回只动 P 的份额，D 的账不动。</para>
    ///
    /// <para>夹具：子件 C 自产 60（无库存）。D 需 20、真实足迹 20 ⇒ 足量合法（先于 P 消费）；
    /// P 需 80、真实足迹仅 40 ⇒ 已知不足被局部撤销。D 带**真实 TaskDependency**（UP→D），
    /// 合法排在 C 齐套之后。撤销 P 后：D 必须存活、时点原样、不计 U；且对**撤销后状态全新重算**仍 ok。
    /// 纯内存、不连库、不跑 Solver。</para>
    /// </summary>
    [Fact]
    public void 撤销后复验_存活消费父件判定与全新重算等价_旧缓存不误判()
    {
        var req = new DomainSolveRequest
        {
            PlanningStart = Day,
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new() { LogicalDemandKey = "C", DemandKey = "O_C", AllocationSequence = 10, MaterialId = 100, DemandSequence = 10, NetOutputQty = 60m },
                new() { LogicalDemandKey = "D", DemandKey = "O_D", AllocationSequence = 13, MaterialId = 300, DemandSequence = 11, NetOutputQty = 20m },
                new() { LogicalDemandKey = "P", DemandKey = "O_P", AllocationSequence = 11, MaterialId = 200, DemandSequence = 12, NetOutputQty = 80m }
            }
        };

        var ctx = new ConstraintContext();
        ctx.CrossMaterialParentToChildren["D"] = new List<string> { "C" };
        ctx.CrossMaterialParentToChildren["P"] = new List<string> { "C" };
        ctx.CrossMaterialEdges[("D", "C")] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = "D", ChildKey = "C", RequiredQty = 20m, LagMinutes = 0m }
        };
        ctx.CrossMaterialEdges[("P", "C")] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = "P", ChildKey = "C", RequiredQty = 80m, LagMinutes = 0m }
        };
        // 四账对称：C 自产 60，D 占 20、P 占 40（合计 60＝事件容量）。
        //   P 本边必要 80、真实足迹仅 40 ⇒ 已知不足；D 必要 20、足迹 20 ⇒ 足量。
        ctx.SharedSupplyCommittedByEdge[("D", "C")] = 20m;
        ctx.SharedSupplyCommittedByEdge[("P", "C")] = 40m;
        ctx.SharedSupplyCommittedByParentSource[("D", "C", "TASK:#UP")] = 20m;
        ctx.SharedSupplyCommittedByParentSource[("P", "C", "TASK:#UP")] = 40m;
        ctx.SharedSupplyConsumedBySource[("C", "TASK:#UP")] = 60m;
        ctx.SharedSupplyConsumedQty["C"] = 60m;

        var up = T("UP", "C", 100, 60m, "CN_MACH", "J101");                 // 完工 hour2
        var dTask = T("DTASK", "D", 300, 20m, "CN_ASSY", "M201", startHour: 3); // 合法排在 C 齐套之后
        var pTask = T("PTASK", "P", 200, 80m, "CN_ASSY", "M102", startHour: 3);
        var tasks = new List<FinalTaskDraft> { up, dTask, pTask };
        var shares = new List<AllocationTaskShare>
        {
            new() { FinalDraftId = "UP", AllocationSequence = 10, ComponentQty = 60m },
            new() { FinalDraftId = "DTASK", AllocationSequence = 13, ComponentQty = 20m },
            new() { FinalDraftId = "PTASK", AllocationSequence = 11, ComponentQty = 80m }
        };
        // D 带真实消费依赖行（UP→D）：复验 CheckTaskDependencies 必须对 D 给出与全新重算一致的判定。
        var deps = new List<FinalTaskPeggingDraft>
        {
            Dep("UP", "DTASK", 100, 300, 20m),
            Dep("UP", "PTASK", 100, 200, 80m)
        };
        var mergeLineage = new Dictionary<string, List<(string DemandKey, decimal ShareQty)>>(StringComparer.Ordinal);

        var (ok, err, materialU) = PhaseFiveCompression.ValidateHardResultForTestWithMaterialU(
            tasks, shares, deps, req, ctx,
            new HashSet<string>(StringComparer.Ordinal), mergeLineage);

        Assert.True(ok, $"撤销 P 后存活消费父件 D 应可继续，实际 err={err}");
        // 违例父件 P 被局部撤销并计真实 U80；子件 C 与合法消费父件 D 存活。
        Assert.DoesNotContain(tasks, t => t.SourceDraftId == "P");
        Assert.Contains(tasks, t => t.SourceDraftId == "C");
        var survivedD = Assert.Single(tasks, t => t.SourceDraftId == "D");
        // D 的时点原样保留（占用窗未被撤销改写）。
        Assert.Equal(Day.AddHours(3), survivedD.PlannedStartTime);
        Assert.Equal(Day.AddHours(4), survivedD.PlannedEndTime);
        Assert.Equal(20m, survivedD.Quantity);
        // D 合法足量 ⇒ 不计 U；P 计真实 U80。
        Assert.DoesNotContain(materialU, u => u.DraftId == "D");
        var pU = materialU.Where(u => u.DraftId == "P").Sum(u => u.UnscheduledQty);
        Assert.True(pU == 80m, $"被撤父件 P 应计真实 U80，实际 {pU}。err={err}");
        // D 的份额与依赖行保留。
        Assert.Contains(shares, s => s.FinalDraftId == "DTASK" && s.AllocationSequence == 13 && s.ComponentQty == 20m);
        Assert.Contains(deps, d => d.UpstreamFinalDraftId == "UP" && d.DownstreamFinalDraftId == "DTASK");

        // **等价证明**：对撤销后的同一状态全新重算（重新建 ledgerReady/四账/必要量），判定仍 ok。
        //   若旧缓存对存活件 D 误判（如把 P 已撤的消费仍算进 D 的可用池而误拒），此处全新重算会与上面分叉。
        var (okFresh, errFresh) = PhaseFiveCompression.ValidateHardResultForTest(
            tasks, shares, deps, req, ctx,
            new HashSet<string>(StringComparer.Ordinal), mergeLineage);
        Assert.True(okFresh, $"撤销后状态全新重算应仍 ok（受影响范围等价），实际 err={errFresh}");
        Assert.Equal(ok, okFresh);
    }

    // ══════════════════════════════════════════════════════════
    // 0号位 f7bf0904 共同版收口函 §2.2：合批锁边界＋批身份（静态风险先反例验证）
    // ══════════════════════════════════════════════════════════

    /// <summary>
    /// **§2.2 合批锁边界（改前必红）**：合批 Task 锚点 A 被**锁定**（ExecutionLockId=777），
    /// 成员 B 消费 C 真实不足（需 80 / 供 50）被局部撤销。存活锚点 A 不在撤销集合（toRevoke={B}），
    /// 旧锁定守卫只查 toRevoke ⇒ 漏查存活锚点；ReduceSharedTaskForRevokedMembers 仍把**锁定物理批**
    /// Quantity 100→60 ⇒ 静默改锁（锁校验只钉时间不钉量，故放行）。
    /// 裁决「锁定物理批不改、不能因锚点不在撤销集合就减量锁定 Task、不安全局部合法闭包撤销或硬拒、不静默改锁」：
    /// 须保持 FAILED 且锁定 Task 原值不动（Quantity/PlannedProcessQty 仍 100、ExecutionLockId 仍在）。
    /// </summary>
    [Fact]
    public void 合批存活锚点被锁定_成员被撤_不得减量锁定物理批_保持FAILED()
    {
        var req = new DomainSolveRequest
        {
            PlanningStart = Day,
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new() { LogicalDemandKey = "C", DemandKey = "O_C", AllocationSequence = 10, MaterialId = 100, DemandSequence = 10, NetOutputQty = 50m },
                new() { LogicalDemandKey = "A", DemandKey = "O_A", AllocationSequence = 11, MaterialId = 200, DemandSequence = 11, NetOutputQty = 60m },
                new() { LogicalDemandKey = "B", DemandKey = "O_B", AllocationSequence = 14, MaterialId = 200, DemandSequence = 14, NetOutputQty = 40m }
            },
            AllocationLineage = new List<AllocationLineage>
            {
                new() { AllocationSequence = 10, DemandKey = "O_C", SupplyType = "INVENTORY", Quantity = 50m, AvailableTime = null },
                new() { AllocationSequence = 11, DemandKey = "O_A", SupplyType = "INVENTORY", Quantity = 60m, AvailableTime = null }
            }
        };
        var ctx = new ConstraintContext();
        ctx.CrossMaterialParentToChildren["B"] = new List<string> { "C" };
        ctx.CrossMaterialEdges[("B", "C")] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = "B", ChildKey = "C", RequiredQty = 80m, LagMinutes = 0m }
        };
        // 四账：B 已消费 C=50，但本边必要 80 ⇒ 真实不足。
        ctx.SharedSupplyCommittedByEdge[("B", "C")] = 50m;
        ctx.SharedSupplyCommittedByParentSource[("B", "C", "LINEAGE:10")] = 50m;
        ctx.SharedSupplyConsumedBySource[("C", "LINEAGE:10")] = 50m;
        ctx.SharedSupplyConsumedQty["C"] = 50m;

        var up = T("UP", "C", 100, 50m, "CN_MACH", "J101");
        // 合批 Task：锚点 A **锁定**（ExecutionLockId=777），Quantity=100（A60+B40），B 经 mergeLineage 并入。
        var merged = T("MERGED", "A", 200, 100m, "CN_ASSY", "M102", lockId: 777L, startHour: 5);
        var tasks = new List<FinalTaskDraft> { up, merged };
        var shares = new List<AllocationTaskShare>
        {
            new() { FinalDraftId = "UP", AllocationSequence = 10, ComponentQty = 50m },
            new() { FinalDraftId = "MERGED", AllocationSequence = 11, ComponentQty = 60m },
            new() { FinalDraftId = "MERGED", AllocationSequence = 14, ComponentQty = 40m }
        };
        var deps = new List<FinalTaskPeggingDraft> { Dep("UP", "MERGED", 100, 200, 80m) };
        var mergeLineage = new Dictionary<string, List<(string DemandKey, decimal ShareQty)>>(StringComparer.Ordinal)
        {
            ["MERGED"] = new List<(string, decimal)> { ("B", 40m) }
        };

        var (ok, err, materialU) = PhaseFiveCompression.ValidateHardResultForTestWithMaterialU(
            tasks, shares, deps, req, ctx,
            new HashSet<string>(StringComparer.Ordinal), mergeLineage);

        // 锁定物理批不得被减量：无法安全隔离 ⇒ 保持 FAILED，锁定 Task 原值不动。
        Assert.False(ok, $"存活锚点被锁定，成员被撤不得静默减量锁定物理批，应保持 FAILED。err={err}");
        var survived = Assert.Single(tasks, t => t.FinalDraftId == "MERGED");
        Assert.Equal(100m, survived.Quantity);
        Assert.Equal(100m, survived.PlannedProcessQty);
        Assert.Equal(777L, survived.ExecutionLockId);
        // 锁定批未被改 ⇒ B 的份额/血缘也不得被静默剔除（保持原 FAILED，原账原样）。
        Assert.Contains(shares, s => s.FinalDraftId == "MERGED" && s.AllocationSequence == 14 && s.ComponentQty == 40m);
        Assert.True(mergeLineage.ContainsKey("MERGED"));
    }

    /// <summary>
    /// **§2.2 批身份 / §2.3 行⑤（静态风险验证：已保护则不改）**：合批 Task 带 StageExecutionBatchDraftKey/
    /// StageExecutionBatchQty（整批声明量，合批时含成员份额）＋ExecutionBatchDraftKey，成员 B 消费 C 真实不足被局部撤销、
    /// 存活锚点 A 减量。按原批/合批契约（L2-b 同批 StageExecutionBatchQty 必须一致；check#8 量闭合用真实需求构成
    /// GetTaskDemandComposition，**不拿 StageExecutionBatchQty 当量值**，见生产注释 M_01 整批 50=A30+B20）：
    /// WithReducedQuantity 须**保留批身份**（StageExecutionBatchDraftKey/StageExecutionBatchQty/ExecutionBatchDraftKey 原值），
    /// 只减 per-task Quantity/PlannedProcessQty/ATS；减量后量闭合仍 ok、A 真实构成 60、B 计真实 U40、批身份一致。
    /// 本例以真实函数证「保留批身份」正确（已保护，不改）；同时核 ATS/U/份额/血缘一致（禁只断言 Task 被删）。
    /// </summary>
    [Fact]
    public void 合批成员被撤_存活锚点减量_批身份StageExecutionBatchQty保留_量闭合一致()
    {
        var req = new DomainSolveRequest
        {
            PlanningStart = Day,
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new() { LogicalDemandKey = "C", DemandKey = "O_C", AllocationSequence = 10, MaterialId = 100, DemandSequence = 10, NetOutputQty = 50m },
                new() { LogicalDemandKey = "A", DemandKey = "O_A", AllocationSequence = 11, MaterialId = 200, DemandSequence = 11, NetOutputQty = 60m },
                new() { LogicalDemandKey = "B", DemandKey = "O_B", AllocationSequence = 14, MaterialId = 200, DemandSequence = 14, NetOutputQty = 40m }
            },
            AllocationLineage = new List<AllocationLineage>
            {
                new() { AllocationSequence = 10, DemandKey = "O_C", SupplyType = "INVENTORY", Quantity = 50m, AvailableTime = null },
                new() { AllocationSequence = 11, DemandKey = "O_A", SupplyType = "INVENTORY", Quantity = 60m, AvailableTime = null }
            }
        };
        var ctx = new ConstraintContext();
        ctx.CrossMaterialParentToChildren["B"] = new List<string> { "C" };
        ctx.CrossMaterialEdges[("B", "C")] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = "B", ChildKey = "C", RequiredQty = 80m, LagMinutes = 0m }
        };
        ctx.SharedSupplyCommittedByEdge[("B", "C")] = 50m;
        ctx.SharedSupplyCommittedByParentSource[("B", "C", "LINEAGE:10")] = 50m;
        ctx.SharedSupplyConsumedBySource[("C", "LINEAGE:10")] = 50m;
        ctx.SharedSupplyConsumedQty["C"] = 50m;

        var up = T("UP", "C", 100, 50m, "CN_MACH", "J101");
        // 合批 Task：锚点 A，Quantity=100（A60+B40），带**批身份**（整批声明量 100）。
        var merged = new FinalTaskDraft
        {
            FinalDraftId = "MERGED", SourceDraftId = "A", MaterialId = 200, FactoryId = 1,
            StageCode = "CN_ASSY", OperationCode = "M102", RouteCode = "R", PathId = 1,
            Quantity = 100m, PlannedProcessQty = 100m, UOM = "PCS",
            PlannedStartTime = Day.AddHours(5), PlannedEndTime = Day.AddHours(6),
            ExecutionBatchDraftKey = "EB1", StageExecutionBatchDraftKey = "SEB1", StageExecutionBatchQty = 100m
        };
        var tasks = new List<FinalTaskDraft> { up, merged };
        var shares = new List<AllocationTaskShare>
        {
            new() { FinalDraftId = "UP", AllocationSequence = 10, ComponentQty = 50m },
            new() { FinalDraftId = "MERGED", AllocationSequence = 11, ComponentQty = 60m },
            new() { FinalDraftId = "MERGED", AllocationSequence = 14, ComponentQty = 40m }
        };
        var deps = new List<FinalTaskPeggingDraft> { Dep("UP", "MERGED", 100, 200, 80m) };
        var mergeLineage = new Dictionary<string, List<(string DemandKey, decimal ShareQty)>>(StringComparer.Ordinal)
        {
            ["MERGED"] = new List<(string, decimal)> { ("B", 40m) }
        };

        var (ok, err, materialU) = PhaseFiveCompression.ValidateHardResultForTestWithMaterialU(
            tasks, shares, deps, req, ctx,
            new HashSet<string>(StringComparer.Ordinal), mergeLineage);

        Assert.True(ok, $"合批成员局部撤销、批身份保留后量闭合应仍 ok，实际 err={err}");
        var survived = Assert.Single(tasks, t => t.FinalDraftId == "MERGED");
        // per-task 物理量减到 A 净 60；批身份（整批声明量/批键）原值保留。
        Assert.Equal(60m, survived.Quantity);
        Assert.Equal(60m, survived.PlannedProcessQty);
        Assert.Equal("SEB1", survived.StageExecutionBatchDraftKey);
        Assert.Equal(100m, survived.StageExecutionBatchQty);
        Assert.Equal("EB1", survived.ExecutionBatchDraftKey);
        Assert.Equal("A", survived.SourceDraftId);
        // B 计真实 U40；A 合法保留不计 U；子件 C 存活。
        var bU = materialU.Where(u => u.DraftId == "B").Sum(u => u.UnscheduledQty);
        Assert.True(bU == 40m, $"被撤合批成员 B 应计真实 U40，实际 {bU}。err={err}");
        Assert.DoesNotContain(materialU, u => u.DraftId == "A");
        Assert.Contains(tasks, t => t.SourceDraftId == "C");
        // ATS：B 份额（seq14）移除、A 份额（seq11=60）保留；血缘清。
        Assert.DoesNotContain(shares, s => s.FinalDraftId == "MERGED" && s.AllocationSequence == 14);
        Assert.Contains(shares, s => s.FinalDraftId == "MERGED" && s.AllocationSequence == 11 && s.ComponentQty == 60m);
        Assert.False(mergeLineage.ContainsKey("MERGED"));
        // 必要边依赖不悬空。
        var alive = new HashSet<string>(tasks.Select(t => t.FinalDraftId), StringComparer.Ordinal);
        Assert.All(deps, d =>
        {
            Assert.Contains(d.UpstreamFinalDraftId, alive);
            Assert.Contains(d.DownstreamFinalDraftId, alive);
        });
    }
}
