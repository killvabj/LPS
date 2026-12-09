using System;
using System.Collections.Generic;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **0号位 v2.24 §2.2 反例③：已知不足不得静默放行。**
///
/// <para>问题：P5 对「已知不足」的边只是不注记时点，`CheckTaskDependencies` 随即退回
/// `upEnd + lag` —— 一条**已被证明拿不到料**的边，反而因为「算不出时点」而按上游完工放行，
/// 比从严还松。0号位 要求走既有内部码做局部未闭合，不得倒推为已满足。</para>
///
/// <para>判据：只有该边**真的被使用过**（依赖里存在 下游=父件、上游=子件 的配对）才算违例；
/// 父件或子件没落定 ⇒ 该边没被执行，不构成违例。</para>
///
/// <para>纯内存、合成夹具，不连库。</para>
/// </summary>
public sealed class K06KnownInsufficientRejectTests
{
    private const string Parent = "P";
    private const string Child = "C";

    private static List<FinalTaskDraft> Tasks() => new()
    {
        new()
        {
            FinalDraftId = "UP", SourceDraftId = Child, MaterialId = 1,
            StageCode = "BJ_MACH", OperationCode = "J703", RouteCode = "NC", PathId = 7,
            PlannedStartTime = new DateTime(2026, 11, 24, 6, 0, 0),
            PlannedEndTime = new DateTime(2026, 11, 24, 8, 0, 0), Quantity = 20m
        },
        new()
        {
            FinalDraftId = "DOWN", SourceDraftId = Parent, MaterialId = 2,
            StageCode = "CN_ASSY", OperationCode = "M102", RouteCode = "ASSY", PathId = 1,
            PlannedStartTime = new DateTime(2026, 12, 9, 16, 0, 0),
            PlannedEndTime = new DateTime(2026, 12, 9, 17, 0, 0), Quantity = 50m
        }
    };

    private static List<FinalTaskPeggingDraft> Deps() => new()
    {
        new()
        {
            UpstreamFinalDraftId = "UP",
            DownstreamFinalDraftId = "DOWN",
            UpstreamMaterialId = 1,
            DownstreamMaterialId = 2,
            Quantity = 50m,
            UOM = string.Empty,
            InheritedPriority = 0,
            DependencyType = "ES",
            LagTime = 0m
        }
    };

    private static List<(string Parent, string Child, decimal Required, decimal Available)> Insufficient()
        => new() { (Parent, Child, 50m, 20m) };

    /// <summary>该边真的被使用了（下游父件任务 + 上游子件任务 + 依赖配对）⇒ 必须判违例。</summary>
    [Fact]
    public void 已知不足且边已被使用_必须判违例()
    {
        var msg = PhaseFiveCompression.CheckKnownInsufficientEdgesForTest(
            Insufficient(), Tasks(), Deps());

        Assert.NotNull(msg);
        Assert.Contains("K06_SHARED_SUPPLY_UNREACHED", msg!, StringComparison.Ordinal);
        Assert.Contains($"parent={Parent}", msg!, StringComparison.Ordinal);
        Assert.Contains($"child={Child}", msg!, StringComparison.Ordinal);
        Assert.Contains("required=50", msg!, StringComparison.Ordinal);
        Assert.Contains("available=20", msg!, StringComparison.Ordinal);
        Assert.Contains("不得按 upEnd 静默放行", msg!, StringComparison.Ordinal);
    }

    /// <summary>没有依赖配对（该边未被执行）⇒ 不构成违例，不得误伤。</summary>
    [Fact]
    public void 无依赖配对_不判违例()
    {
        var msg = PhaseFiveCompression.CheckKnownInsufficientEdgesForTest(
            Insufficient(), Tasks(), new List<FinalTaskPeggingDraft>());

        Assert.Null(msg);
    }

    /// <summary>边与任务都在，但依赖指向的是另一对（父子对不上）⇒ 不判违例。</summary>
    [Fact]
    public void 依赖配对不匹配_不判违例()
    {
        var deps = new List<FinalTaskPeggingDraft>
        {
            new()
            {
                UpstreamFinalDraftId = "DOWN",       // 指向错位（父/子对不上）
                DownstreamFinalDraftId = "UP",
                UpstreamMaterialId = 2,
                DownstreamMaterialId = 1,
                Quantity = 50m,
                UOM = string.Empty,
                InheritedPriority = 0,
                DependencyType = "ES",
                LagTime = 0m
            }
        };

        var msg = PhaseFiveCompression.CheckKnownInsufficientEdgesForTest(
            Insufficient(), Tasks(), deps);

        Assert.Null(msg);
    }

    /// <summary>
    /// 0号位 v2.29 §2.4：「**未生成边不能等同未消费**」——
    /// 没有 TaskDependency 配对，但四账里该边**已实际消费** ⇒ 仍必须判违例。
    /// </summary>
    [Fact]
    public void 无依赖配对但四账已消费_仍判违例()
    {
        var constraints = new ConstraintContext();
        constraints.SharedSupplyCommittedByEdge[(Parent, Child)] = 20m;

        var msg = PhaseFiveCompression.CheckKnownInsufficientEdgesForTest(
            Insufficient(), Tasks(), new List<FinalTaskPeggingDraft>(), constraints);

        Assert.NotNull(msg);
        Assert.Contains("K06_SHARED_SUPPLY_UNREACHED", msg!, StringComparison.Ordinal);
        Assert.Contains("consumed=20", msg!, StringComparison.Ordinal);
        Assert.Contains("缺依赖行不能等同未消费", msg!, StringComparison.Ordinal);
    }

    /// <summary>没有依赖配对、四账也没有消费 ⇒ 该边确实没被执行，不构成违例（不得误伤）。</summary>
    [Fact]
    public void 无依赖配对且未消费_不判违例()
    {
        var msg = PhaseFiveCompression.CheckKnownInsufficientEdgesForTest(
            Insufficient(), Tasks(), new List<FinalTaskPeggingDraft>(), new ConstraintContext());

        Assert.Null(msg);
    }

    /// <summary>没有已知不足的边 ⇒ 直接通过（零回归）。</summary>
    [Fact]
    public void 无已知不足_直接通过()
    {
        var msg = PhaseFiveCompression.CheckKnownInsufficientEdgesForTest(
            new List<(string Parent, string Child, decimal Required, decimal Available)>(),
            Tasks(), Deps());

        Assert.Null(msg);
    }
}
