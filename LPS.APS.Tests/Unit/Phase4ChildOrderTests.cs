using System.Collections.Generic;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **0号位 主账 v1.20 §6 / A1「已证错误止错」**：
/// `PhaseFourLocalRepair.OrderChildrenBeforeParents` 必须**每条物理父子边只处理一次**，
/// 不得因同一 child 在边列表里重复出现而重复计数/重复减计数，导致父件在子件未全部处理完时提前发射。
///
/// 本类锁四种形态：重复边、多层、多父共享同一子件、输入行序变化。
/// 纯内存，不触库。
/// </summary>
public class Phase4ChildOrderTests
{
    private static ConstraintContext Ctx(Dictionary<string, List<string>> map)
        => new() { CrossMaterialParentToChildren = map };

    [Fact]
    public void 重复边不会让父件提前发射()
    {
        // P 的子件列表里 A 出现两次（同一物理边多行），另有 B
        var ctx = Ctx(new Dictionary<string, List<string>>
        {
            ["P"] = new() { "A", "A", "B" }
        });

        var ordered = PhaseFourLocalRepair.OrderChildrenBeforeParents(
            new List<string> { "P", "A", "B" }, ctx);

        Assert.Equal(new[] { "A", "B", "P" }, ordered);
    }

    [Fact]
    public void 多层链按层展开_子先于父()
    {
        var ctx = Ctx(new Dictionary<string, List<string>>
        {
            ["P"] = new() { "A", "B" },
            ["G"] = new() { "P" }
        });

        var ordered = PhaseFourLocalRepair.OrderChildrenBeforeParents(
            new List<string> { "G", "P", "A", "B" }, ctx);

        Assert.Equal(new[] { "A", "B", "P", "G" }, ordered);
    }

    [Fact]
    public void 多父共享同一子件_两父都在子件之后()
    {
        var ctx = Ctx(new Dictionary<string, List<string>>
        {
            ["P1"] = new() { "A", "B" },
            ["P2"] = new() { "A" }
        });

        var ordered = PhaseFourLocalRepair.OrderChildrenBeforeParents(
            new List<string> { "P1", "P2", "A", "B" }, ctx);

        Assert.Equal(new[] { "A", "B", "P1", "P2" }, ordered);
    }

    [Fact]
    public void 交换输入行序_仍满足子先于父()
    {
        var ctx = Ctx(new Dictionary<string, List<string>>
        {
            ["P"] = new() { "A", "B" }
        });

        var ordered = PhaseFourLocalRepair.OrderChildrenBeforeParents(
            new List<string> { "B", "P", "A" }, ctx);

        Assert.True(ordered.IndexOf("A") < ordered.IndexOf("P"));
        Assert.True(ordered.IndexOf("B") < ordered.IndexOf("P"));
        Assert.Equal(3, ordered.Count);
    }

    // ── 2026-11-29（0号位 主账 v1.21 §2 A1-拓扑）：r14516 的「每轮减计数」仍重复扣边，重写为稳定 Kahn ──

    [Fact]
    public void 零号位反例_多层不对称分支不重复扣边()
    {
        // P→{A,C}, C→B, B→D，输入 [P,C,B,A,D]
        var ctx = Ctx(new Dictionary<string, List<string>>
        {
            ["P"] = new() { "A", "C" },
            ["C"] = new() { "B" },
            ["B"] = new() { "D" }
        });

        var ordered = PhaseFourLocalRepair.OrderChildrenBeforeParents(
            new List<string> { "P", "C", "B", "A", "D" }, ctx);

        Assert.Equal(new[] { "A", "D", "B", "C", "P" }, ordered);
    }

    [Fact]
    public void 反例结构_交换输入行序仍子先父后()
    {
        var ctx = Ctx(new Dictionary<string, List<string>>
        {
            ["P"] = new() { "A", "C" },
            ["C"] = new() { "B" },
            ["B"] = new() { "D" }
        });

        var ordered = PhaseFourLocalRepair.OrderChildrenBeforeParents(
            new List<string> { "D", "B", "C", "A", "P" }, ctx);

        Assert.True(ordered.IndexOf("A") < ordered.IndexOf("P"));
        Assert.True(ordered.IndexOf("C") < ordered.IndexOf("P"));
        Assert.True(ordered.IndexOf("B") < ordered.IndexOf("C"));
        Assert.True(ordered.IndexOf("D") < ordered.IndexOf("B"));
        Assert.Equal(5, ordered.Count);
    }

    [Fact]
    public void 成环_尾部追加不丢需求()
    {
        // P→C, C→P 成环，无合法拓扑序 ⇒ 两个都保留、不丢、不死循环
        var ctx = Ctx(new Dictionary<string, List<string>>
        {
            ["P"] = new() { "C" },
            ["C"] = new() { "P" }
        });

        var ordered = PhaseFourLocalRepair.OrderChildrenBeforeParents(
            new List<string> { "P", "C" }, ctx);

        Assert.Equal(2, ordered.Count);
        Assert.Contains("P", ordered);
        Assert.Contains("C", ordered);
    }

    [Fact]
    public void 自边_不因依赖自己而死锁()
    {
        // P 的子件列表里含 P 自己（自边）⇒ 自边剔除，只等 A
        var ctx = Ctx(new Dictionary<string, List<string>>
        {
            ["P"] = new() { "P", "A" }
        });

        var ordered = PhaseFourLocalRepair.OrderChildrenBeforeParents(
            new List<string> { "P", "A" }, ctx);

        Assert.True(ordered.IndexOf("A") < ordered.IndexOf("P"));
    }

    [Fact]
    public void 外部前置_不在队列里的子件不计入入度()
    {
        // P 依赖 X（不在本队列，由其它机制处理）与 A ⇒ 本排序只等 A，不等 X
        var ctx = Ctx(new Dictionary<string, List<string>>
        {
            ["P"] = new() { "X", "A" }
        });

        var ordered = PhaseFourLocalRepair.OrderChildrenBeforeParents(
            new List<string> { "P", "A" }, ctx);

        Assert.True(ordered.IndexOf("A") < ordered.IndexOf("P"));
    }
}
