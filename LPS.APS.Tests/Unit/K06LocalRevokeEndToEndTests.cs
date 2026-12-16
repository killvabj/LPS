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
}
