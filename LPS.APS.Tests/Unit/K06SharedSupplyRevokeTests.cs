using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **2026-12-16 四账对称回滚固定正反例（1号位 自建，不改他人测试）。**
///
/// <para>背景：实证 `PhaseFiveCompression` check #5 剔除路径原先只删 Task/Share/Dependency，
/// **四本共享供给账未同步** ⇒ 被剔 Task 原占的供给仍记「已消费」，后续需求按虚高已消费判可用量。
/// 本次新增 `RevokeSharedSupplyForParents` 补齐同步，本类钉住其行为。</para>
///
/// <para>纯内存夹具，不连库、不跑 Solver、不落盘。</para>
/// </summary>
public sealed class K06SharedSupplyRevokeTests
{
    private const string P1 = "P1";
    private const string P2 = "P2";
    private const string C = "C";
    private const string S1 = "S1";
    private const string S2 = "S2";

    /// <summary>P1 占 S1=30 / S2=20（共 50）；P2 占 S1=10（共 10）；子件总消费 60。</summary>
    private static ConstraintContext Baseline()
    {
        var c = new ConstraintContext();
        c.SharedSupplyCommittedByParentSource[(P1, C, S1)] = 30m;
        c.SharedSupplyCommittedByParentSource[(P1, C, S2)] = 20m;
        c.SharedSupplyCommittedByParentSource[(P2, C, S1)] = 10m;
        c.SharedSupplyCommittedByEdge[(P1, C)] = 50m;
        c.SharedSupplyCommittedByEdge[(P2, C)] = 10m;
        c.SharedSupplyConsumedBySource[(C, S1)] = 40m;
        c.SharedSupplyConsumedBySource[(C, S2)] = 20m;
        c.SharedSupplyConsumedQty[C] = 60m;
        return c;
    }

    [Fact]
    public void 撤销一个父件_四账逐笔对称扣回()
    {
        var c = Baseline();

        PhaseFiveCompression.RevokeSharedSupplyForParentsForTest(c, new[] { P1 });

        Assert.False(c.SharedSupplyCommittedByParentSource.ContainsKey((P1, C, S1)));
        Assert.False(c.SharedSupplyCommittedByParentSource.ContainsKey((P1, C, S2)));
        Assert.Equal(10m, c.SharedSupplyCommittedByParentSource[(P2, C, S1)]);

        Assert.False(c.SharedSupplyCommittedByEdge.ContainsKey((P1, C)));
        Assert.Equal(10m, c.SharedSupplyCommittedByEdge[(P2, C)]);

        Assert.Equal(10m, c.SharedSupplyConsumedBySource[(C, S1)]);
        Assert.False(c.SharedSupplyConsumedBySource.ContainsKey((C, S2)));

        Assert.Equal(10m, c.SharedSupplyConsumedQty[C]);
    }

    [Fact]
    public void 撤销不动其它父件的份额()
    {
        var c = Baseline();
        var p2Before = c.SharedSupplyCommittedByParentSource[(P2, C, S1)];
        var p2EdgeBefore = c.SharedSupplyCommittedByEdge[(P2, C)];

        PhaseFiveCompression.RevokeSharedSupplyForParentsForTest(c, new[] { P1 });

        Assert.Equal(p2Before, c.SharedSupplyCommittedByParentSource[(P2, C, S1)]);
        Assert.Equal(p2EdgeBefore, c.SharedSupplyCommittedByEdge[(P2, C)]);
        Assert.Equal(p2Before, c.SharedSupplyConsumedQty[C]);
    }

    [Fact]
    public void 全部父件撤销后_四账清空不留残值()
    {
        var c = Baseline();

        PhaseFiveCompression.RevokeSharedSupplyForParentsForTest(c, new[] { P1, P2 });

        Assert.Empty(c.SharedSupplyCommittedByParentSource);
        Assert.Empty(c.SharedSupplyCommittedByEdge);
        Assert.Empty(c.SharedSupplyConsumedBySource);
        Assert.Empty(c.SharedSupplyConsumedQty);
    }

    [Fact]
    public void 重复撤销同一父件_幂等且不产生负值()
    {
        var c = Baseline();

        PhaseFiveCompression.RevokeSharedSupplyForParentsForTest(c, new[] { P1 });
        PhaseFiveCompression.RevokeSharedSupplyForParentsForTest(c, new[] { P1 });

        Assert.Equal(10m, c.SharedSupplyConsumedQty[C]);
        Assert.Equal(10m, c.SharedSupplyConsumedBySource[(C, S1)]);
        Assert.All(c.SharedSupplyConsumedQty.Values, v => Assert.True(v >= 0m));
        Assert.All(c.SharedSupplyConsumedBySource.Values, v => Assert.True(v >= 0m));
    }

    [Fact]
    public void 空名单与空键与不存在父件_不改任何账()
    {
        var c = Baseline();

        PhaseFiveCompression.RevokeSharedSupplyForParentsForTest(c, Array.Empty<string>());
        PhaseFiveCompression.RevokeSharedSupplyForParentsForTest(c, new[] { string.Empty });
        PhaseFiveCompression.RevokeSharedSupplyForParentsForTest(c, new[] { "NOT_EXIST" });

        Assert.Equal(60m, c.SharedSupplyConsumedQty[C]);
        Assert.Equal(3, c.SharedSupplyCommittedByParentSource.Count);
        Assert.Equal(2, c.SharedSupplyCommittedByEdge.Count);
    }

    [Fact]
    public void 重复键去重_不会扣两次()
    {
        var c = Baseline();

        PhaseFiveCompression.RevokeSharedSupplyForParentsForTest(c, new[] { P1, P1, P1 });

        Assert.Equal(10m, c.SharedSupplyConsumedQty[C]);
        Assert.Equal(10m, c.SharedSupplyConsumedBySource[(C, S1)]);
    }
}
