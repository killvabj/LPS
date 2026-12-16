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

    // ── 0号位 r15099 裁决 v1.2 §2.3：扣回来源账先证明细存在/各维对称/剩余非负；
    //    证不了返回 false 且一笔不动，不得借 left≤0 即 Remove / 缺键静默跳过吞错账。
    //    直调钩子绕过硬闸，直接打到 RevokeSharedSupplyForParents 的吞账路径（鉴别例）。 ──

    [Fact]
    public void 对称账_扣回返回true_契约钉住()
    {
        var c = Baseline();

        var ok = PhaseFiveCompression.RevokeSharedSupplyForParentsForTest(c, new[] { P1 });

        Assert.True(ok);
        Assert.Equal(10m, c.SharedSupplyConsumedQty[C]);
    }

    [Fact]
    public void 来源账缺键_扣回须拒绝且账原样不动_不得吞错账()
    {
        var c = Baseline();
        // committed 侧 P1 占 S1=30，但 consumed 侧缺 (C,S1) 键 ⇒ 明细不存在，无法对称扣回。
        c.SharedSupplyConsumedBySource.Remove((C, S1));

        var ok = PhaseFiveCompression.RevokeSharedSupplyForParentsForTest(c, new[] { P1 });

        Assert.False(ok); // 证不了安全 ⇒ 拒绝
        // 一笔不动：committed 不得被 Remove（旧 void 实现会删 committed 却跳过 consumed ⇒ 账分歧）。
        Assert.Equal(30m, c.SharedSupplyCommittedByParentSource[(P1, C, S1)]);
        Assert.Equal(20m, c.SharedSupplyCommittedByParentSource[(P1, C, S2)]);
        Assert.Equal(50m, c.SharedSupplyCommittedByEdge[(P1, C)]);
        Assert.False(c.SharedSupplyConsumedBySource.ContainsKey((C, S1)));
        Assert.Equal(20m, c.SharedSupplyConsumedBySource[(C, S2)]);
        Assert.Equal(60m, c.SharedSupplyConsumedQty[C]);
    }

    [Fact]
    public void 来源账不足_left负_扣回须拒绝不得Remove吞()
    {
        var c = Baseline();
        // consumed (C,S1)=10 < P1 待扣 S1=30 ⇒ left=10-30=-20<0。
        // 旧 void 实现 left≤0 即 Remove ⇒ 把真实剩余的 10 也吞掉、committed 30 被删 ⇒ 错账消失。
        c.SharedSupplyConsumedBySource[(C, S1)] = 10m;

        var ok = PhaseFiveCompression.RevokeSharedSupplyForParentsForTest(c, new[] { P1 });

        Assert.False(ok);
        // 真实剩余 10 必须保留（不得被 Remove），committed 原值不动。
        Assert.Equal(10m, c.SharedSupplyConsumedBySource[(C, S1)]);
        Assert.Equal(30m, c.SharedSupplyCommittedByParentSource[(P1, C, S1)]);
        Assert.Equal(50m, c.SharedSupplyCommittedByEdge[(P1, C)]);
        Assert.Equal(60m, c.SharedSupplyConsumedQty[C]);
    }

    [Fact]
    public void 子件级消费总量不足_扣回须拒绝且不动账()
    {
        var c = Baseline();
        // 逐来源够扣（S1=40≥30、S2=20≥20），但子件级 ConsumedQty=40 < P1 待扣合计 50 ⇒ 维度不对称。
        c.SharedSupplyConsumedQty[C] = 40m;

        var ok = PhaseFiveCompression.RevokeSharedSupplyForParentsForTest(c, new[] { P1 });

        Assert.False(ok);
        Assert.Equal(40m, c.SharedSupplyConsumedQty[C]);
        Assert.Equal(30m, c.SharedSupplyCommittedByParentSource[(P1, C, S1)]);
        Assert.Equal(40m, c.SharedSupplyConsumedBySource[(C, S1)]);
    }

    // ── 0号位 f7bf0904 共同版收口函 §2.2 / §2.3 行4：Edge 正量但缺 ParentSource 明细 ⇒ 不对称，
    //    不得借「两扣减字典空直接 true」删 Edge 遗留 Consumed 吞错账；负 ParentSource 跳过非证合法。 ──

    /// <summary>
    /// **§2.2 缺来源（改前必红）**：Edge(P1,C)=5 正量，但 ParentSource 完全缺行、Consumed 侧仍有量。
    /// 旧 CanSafelyRevokeSharedSupply 只从已存在正 ParentSource 行算扣减 ⇒ 两扣减字典空 ⇒ 直接 true ⇒
    /// RevokeSharedSupplyForParents 删 Edge 却遗留 Consumed 账（不满足四账对称）。须拒绝且一笔不动。
    /// </summary>
    [Fact]
    public void Edge正量但缺ParentSource_扣回须拒绝且账原样不动_不得吞账()
    {
        var c = new ConstraintContext();
        c.SharedSupplyCommittedByEdge[(P1, C)] = 5m;          // Edge 正量
        // ParentSource 完全缺行（无任何 (P1,C,*) 明细）
        c.SharedSupplyConsumedBySource[(C, S1)] = 5m;         // Consumed 侧仍有量
        c.SharedSupplyConsumedQty[C] = 5m;

        var ok = PhaseFiveCompression.RevokeSharedSupplyForParentsForTest(c, new[] { P1 });

        Assert.False(ok); // Edge 正量但无 ParentSource 明细 ⇒ 不对称，不得吞账
        // 一笔不动：Edge 不得被删（旧实现删 Edge 遗留 Consumed ⇒ 账分歧）。
        Assert.Equal(5m, c.SharedSupplyCommittedByEdge[(P1, C)]);
        Assert.Equal(5m, c.SharedSupplyConsumedBySource[(C, S1)]);
        Assert.Equal(5m, c.SharedSupplyConsumedQty[C]);
    }

    /// <summary>
    /// **§2.2 负来源（改前必红）**：ParentSource 含负量行 ⇒ 错账，不得「qty&lt;=0 即跳过」当已合法。
    /// 须拒绝且账原样不动（负行保留，不被静默跳过吞掉）。
    /// </summary>
    [Fact]
    public void 负ParentSource_扣回须拒绝不得跳过吞账()
    {
        var c = Baseline();
        c.SharedSupplyCommittedByParentSource[(P1, C, S1)] = -5m;   // 负账（原 30 → -5）

        var ok = PhaseFiveCompression.RevokeSharedSupplyForParentsForTest(c, new[] { P1 });

        Assert.False(ok); // 负 ParentSource 非证合法 ⇒ 拒绝
        Assert.Equal(-5m, c.SharedSupplyCommittedByParentSource[(P1, C, S1)]);  // 负行原样保留
        Assert.Equal(50m, c.SharedSupplyCommittedByEdge[(P1, C)]);
        Assert.Equal(60m, c.SharedSupplyConsumedQty[C]);
    }
}
