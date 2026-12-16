using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **2026-12-16 CHAIN-1 固定反例（1号位 自建，不改他人测试）——直接驱动生产函数。**
///
/// <para>v1.9 §3 CHAIN-1：「DemandChainResolver：物料级链为空而真实 Binding 合法；同物料多链，固定 A/B；
/// 有效链缺 OP 但 LT 合法；真实缺链/Dept/OP ⇒ 有合法绑定不误停…缺真实必要事实才 U」。
/// v1.9 §2 要求「先运行生产函数」，故本类**直接调** <see cref="DemandChainResolver.BuildIndex"/>
/// 与 <see cref="DemandChainResolver.TryResolve"/>，不做离线复刻。</para>
///
/// <para>**为什么必须有这一组**：D1 归因时我方曾按「物料级 `StageSequenceChains` 有无」判缺链，
/// 而本 Request 新契约在场（链目录 55 行 ＋ 绑定 111,457 行）⇒ `HasNewContract=true` ⇒ **根本不回落旧载体**。
/// 按旧载体分类会同时误判「缺链」与「有链」。本类把取源优先级与八种判定逐条钉死。</para>
///
/// <para>纯内存夹具，不连库、不跑批、不落盘。</para>
/// </summary>
public sealed class K06Chain1BindingResolveTests
{
    private const string D1 = "999745_1";
    private const string D2 = "999745_2";
    private const int Mat = 753972;

    private static StageSequenceStep S(string code, int seq) => new() { StageCode = code, StageSeq = seq };

    private static StageChainDefinition Def(string refId, string scope, params StageSequenceStep[] stages)
        => new()
        {
            ChainRefId = refId,
            StageScopeType = scope,
            ChainSignature = string.Join("|", stages.OrderBy(x => x.StageSeq).Select(x => $"{x.StageSeq}:{x.StageCode}")),
            Stages = stages.ToList()
        };

    private static DemandStageChainBinding Bind(
        string key, string? refId, string status, string scope = "ROOT", string bindingKey = "ROOT|B1|-|-")
        => new()
        {
            LogicalDemandKey = key, BindingKey = bindingKey, ChainRefId = refId,
            Status = status, StageScopeType = scope
        };

    private static LogicalProductionDemand Demand(string key, int mat = Mat)
        => new() { LogicalDemandKey = key, MaterialId = mat, NetOutputQty = 10m };

    private static DomainSolveRequest Req(
        List<StageChainDefinition>? defs = null,
        List<DemandStageChainBinding>? binds = null,
        List<StageSequenceChain>? legacy = null)
        => new()
        {
            StageChainDefinitions = defs ?? new List<StageChainDefinition>(),
            DemandStageChainBindings = binds ?? new List<DemandStageChainBinding>(),
            StageSequenceChains = legacy ?? new List<StageSequenceChain>()
        };

    private static (bool Ok, DemandChainResolver.ChainSource Src, IReadOnlyList<StageSequenceStep> Stages) Run(
        DomainSolveRequest req, string key, int mat = Mat)
    {
        var idx = DemandChainResolver.BuildIndex(req);
        var ok = DemandChainResolver.TryResolve(idx, Demand(key, mat), out var stages, out var src);
        return (ok, src, stages);
    }

    private static List<StageSequenceChain> Legacy(int mat, params StageSequenceStep[] stages)
        => new() { new StageSequenceChain { MaterialId = mat, Stages = stages.ToList() } };

    // ══════════════════════════════════════════════════════════
    // ① 取源优先级 —— 我方 D1 踩过的坑，逐条钉死
    // ══════════════════════════════════════════════════════════

    /// <summary>**CHAIN-1 核心**：物料级链**完全没有**该物料，但真实 Binding 合法 ⇒ 必须取到链，不得误停。</summary>
    [Fact]
    public void 物料级链为空而真实Binding合法_必须取到链不误停()
    {
        var req = Req(
            defs: new List<StageChainDefinition> { Def("ROOT:10:CN_MACH|20:CN_SURF", "ROOT", S("CN_MACH", 10), S("CN_SURF", 20)) },
            binds: new List<DemandStageChainBinding> { Bind(D1, "ROOT:10:CN_MACH|20:CN_SURF", StageChainBindingStatus.Resolved) },
            legacy: new List<StageSequenceChain>());   // 物料级链空

        var (ok, src, stages) = Run(req, D1);

        Assert.True(ok);
        Assert.Equal(DemandChainResolver.ChainSource.Binding, src);
        Assert.Equal(new[] { "CN_MACH", "CN_SURF" }, stages.Select(x => x.StageCode));
    }

    /// <summary>
    /// **新契约在场 ⇒ 不回落**：物料级链**有**该物料，但本需求无绑定行 ⇒ `BindingAbsent`，
    /// **不得**拿旧载体顶替（0号位 v1.2 DTO-08「不允许新合同缺失时静默旧字段兜底」）。
    /// </summary>
    [Fact]
    public void 新契约在场但本需求无绑定行_BindingAbsent且不回落旧载体()
    {
        var req = Req(
            defs: new List<StageChainDefinition> { Def("ROOT:10:CN_MACH", "ROOT", S("CN_MACH", 10)) },
            binds: new List<DemandStageChainBinding> { Bind(D2, "ROOT:10:CN_MACH", StageChainBindingStatus.Resolved) },
            legacy: Legacy(Mat, S("CN_MACH", 10), S("CN_SURF", 20)));   // 旧载体有该物料

        var (ok, src, _) = Run(req, D1);   // D1 无绑定行

        Assert.False(ok);
        Assert.Equal(DemandChainResolver.ChainSource.BindingAbsent, src);
    }

    /// <summary>**合法兼容边界**：整个请求都没带新契约（老载荷/单测）⇒ 回落物料级链，`LegacyMaterial`。</summary>
    [Fact]
    public void 老载荷无任何新契约_合法回落物料级链()
    {
        var req = Req(legacy: Legacy(Mat, S("CN_MACH", 10), S("CN_SURF", 20)));

        var (ok, src, stages) = Run(req, D1);

        Assert.True(ok);
        Assert.Equal(DemandChainResolver.ChainSource.LegacyMaterial, src);
        Assert.Equal(2, stages.Count);
    }

    /// <summary>
    /// **判据是原始集合非空，不是索引成功数**：新契约内容全无效（绑定缺 LogicalDemandKey、
    /// 定义缺 ChainRefId）⇒ 两表皆空，但**仍不得**退回旧载体（`:174-179` 明文）。
    /// </summary>
    [Fact]
    public void 新契约内容全无效_仍不回落旧载体()
    {
        var req = Req(
            defs: new List<StageChainDefinition> { new() { ChainRefId = "", Stages = new[] { S("CN_MACH", 10) } } },
            binds: new List<DemandStageChainBinding> { new() { LogicalDemandKey = "", ChainRefId = "X", Status = StageChainBindingStatus.Resolved } },
            legacy: Legacy(Mat, S("CN_MACH", 10)));

        var (ok, src, _) = Run(req, D1);

        Assert.False(ok);
        Assert.Equal(DemandChainResolver.ChainSource.BindingAbsent, src);
    }

    /// <summary>**同物料多链**：两个需求各绑各的链 ⇒ 各取各的，不串链（旧物料级载体做不到）。</summary>
    [Fact]
    public void 同物料多链_两需求各绑各的_不串链()
    {
        var req = Req(
            defs: new List<StageChainDefinition>
            {
                Def("ROOT:10:CN_MACH", "ROOT", S("CN_MACH", 10)),
                Def("ROOT:10:BJ_MACH|20:BJ_SURF", "ROOT", S("BJ_MACH", 10), S("BJ_SURF", 20))
            },
            binds: new List<DemandStageChainBinding>
            {
                Bind(D1, "ROOT:10:CN_MACH", StageChainBindingStatus.Resolved),
                Bind(D2, "ROOT:10:BJ_MACH|20:BJ_SURF", StageChainBindingStatus.Resolved)
            });

        var (_, _, s1) = Run(req, D1);
        var (_, _, s2) = Run(req, D2);

        Assert.Equal(new[] { "CN_MACH" }, s1.Select(x => x.StageCode));
        Assert.Equal(new[] { "BJ_MACH", "BJ_SURF" }, s2.Select(x => x.StageCode));
    }

    // ══════════════════════════════════════════════════════════
    // ② 八种判定逐条（真实 CYL 只落两态，其余六态也必须可达且 fail-closed）
    // ══════════════════════════════════════════════════════════

    [Theory]
    [InlineData(StageChainBindingStatus.NoChain)]
    [InlineData(StageChainBindingStatus.NoAnchor)]
    [InlineData(StageChainBindingStatus.Conflict)]
    public void 上游自判无链的三种Status_均BindingNoChain且不回落(string status)
    {
        var req = Req(
            defs: new List<StageChainDefinition> { Def("ROOT:10:CN_MACH", "ROOT", S("CN_MACH", 10)) },
            binds: new List<DemandStageChainBinding> { Bind(D1, "ROOT:10:CN_MACH", status) },
            legacy: Legacy(Mat, S("CN_MACH", 10)));

        var (ok, src, _) = Run(req, D1);

        Assert.False(ok);
        Assert.Equal(DemandChainResolver.ChainSource.BindingNoChain, src);
    }

    [Theory]
    [InlineData(StageChainBindingStatus.Resolved)]
    [InlineData(StageChainBindingStatus.ParentEdgeScoped)]
    [InlineData(StageChainBindingStatus.UnverifiedIdentity)]
    public void 三种可用Status_均取到链(string status)
    {
        var scope = status == StageChainBindingStatus.ParentEdgeScoped ? "EDGE" : "ROOT";
        var req = Req(
            defs: new List<StageChainDefinition> { Def("X", scope, S("CN_MACH", 10)) },
            binds: new List<DemandStageChainBinding> { Bind(D1, "X", status, scope) });

        var (ok, src, stages) = Run(req, D1);

        Assert.True(ok);
        Assert.Equal(DemandChainResolver.ChainSource.Binding, src);
        Assert.Single(stages);
    }

    [Fact]
    public void 多绑定RefId不一致_BindingAmbiguous不任取()
    {
        var req = Req(
            defs: new List<StageChainDefinition> { Def("A", "ROOT", S("CN_MACH", 10)), Def("B", "ROOT", S("BJ_MACH", 10)) },
            binds: new List<DemandStageChainBinding>
            {
                Bind(D1, "A", StageChainBindingStatus.Resolved, "ROOT", "ROOT|B1|-|1"),
                Bind(D1, "B", StageChainBindingStatus.Resolved, "ROOT", "ROOT|B1|-|2")
            });

        var (ok, src, _) = Run(req, D1);

        Assert.False(ok);
        Assert.Equal(DemandChainResolver.ChainSource.BindingAmbiguous, src);
    }

    /// <summary>同 Ref 但 Status 不一致 ⇒ 冲突，**不得取首条了事**（v1.3 §4.5）。</summary>
    [Fact]
    public void 同Ref但Status不一致_BindingStatusConflict()
    {
        var req = Req(
            defs: new List<StageChainDefinition> { Def("A", "ROOT", S("CN_MACH", 10)) },
            binds: new List<DemandStageChainBinding>
            {
                Bind(D1, "A", StageChainBindingStatus.Resolved, "ROOT", "ROOT|B1|-|1"),
                Bind(D1, "A", StageChainBindingStatus.NoChain, "ROOT", "ROOT|B1|-|2")
            });

        var (ok, src, _) = Run(req, D1);

        Assert.False(ok);
        Assert.Equal(DemandChainResolver.ChainSource.BindingStatusConflict, src);
    }

    [Fact]
    public void 绑定指向目录没有的Ref_BindingDangling()
    {
        var req = Req(
            defs: new List<StageChainDefinition> { Def("A", "ROOT", S("CN_MACH", 10)) },
            binds: new List<DemandStageChainBinding> { Bind(D1, "NOT_IN_CATALOG", StageChainBindingStatus.Resolved) });

        var (ok, src, _) = Run(req, D1);

        Assert.False(ok);
        Assert.Equal(DemandChainResolver.ChainSource.BindingDangling, src);
    }

    [Fact]
    public void 目录里该Ref的Stages为空_BindingDangling()
    {
        var req = Req(
            defs: new List<StageChainDefinition> { Def("A", "ROOT") },
            binds: new List<DemandStageChainBinding> { Bind(D1, "A", StageChainBindingStatus.Resolved) });

        var (ok, src, _) = Run(req, D1);

        Assert.False(ok);
        Assert.Equal(DemandChainResolver.ChainSource.BindingDangling, src);
    }

    /// <summary>**不等价**重复定义 ⇒ DefinitionConflict，不任取其一（v1.3 §4.5）。</summary>
    [Fact]
    public void 同RefId不等价重复定义_DefinitionConflict()
    {
        var req = Req(
            defs: new List<StageChainDefinition>
            {
                Def("A", "ROOT", S("CN_MACH", 10)),
                Def("A", "ROOT", S("CN_MACH", 10), S("CN_SURF", 20))
            },
            binds: new List<DemandStageChainBinding> { Bind(D1, "A", StageChainBindingStatus.Resolved) });

        var (ok, src, _) = Run(req, D1);

        Assert.False(ok);
        Assert.Equal(DemandChainResolver.ChainSource.DefinitionConflict, src);
    }

    /// <summary>**等价**重复定义 ⇒ 去重放行，**不算冲突**（否则会把合法输入误杀）。</summary>
    [Fact]
    public void 同RefId等价重复定义_去重放行不算冲突()
    {
        var req = Req(
            defs: new List<StageChainDefinition>
            {
                Def("A", "ROOT", S("CN_MACH", 10), S("CN_SURF", 20)),
                Def("A", "ROOT", S("CN_MACH", 10), S("CN_SURF", 20))
            },
            binds: new List<DemandStageChainBinding> { Bind(D1, "A", StageChainBindingStatus.Resolved) });

        var (ok, src, stages) = Run(req, D1);

        Assert.True(ok);
        Assert.Equal(DemandChainResolver.ChainSource.Binding, src);
        Assert.Equal(2, stages.Count);
    }

    /// <summary>
    /// **角色逐行复核**：首行角色对、**后行错** ⇒ 仍须拒（2026-12-02 收紧；
    /// 旧实现只比首行会静默吞掉错角色行，且结果随 BindingKey 排序漂移）。
    /// </summary>
    [Fact]
    public void 多绑定首行角色对后行错_仍BindingRoleMismatch()
    {
        var req = Req(
            defs: new List<StageChainDefinition> { Def("A", "ROOT", S("CN_MACH", 10)) },
            binds: new List<DemandStageChainBinding>
            {
                Bind(D1, "A", StageChainBindingStatus.Resolved, "ROOT", "ROOT|B1|-|1"),
                Bind(D1, "A", StageChainBindingStatus.Resolved, "EDGE", "ROOT|B1|-|2")
            });

        var (ok, src, _) = Run(req, D1);

        Assert.False(ok);
        Assert.Equal(DemandChainResolver.ChainSource.BindingRoleMismatch, src);
    }

    [Fact]
    public void 角色一致_正常取链()
    {
        var req = Req(
            defs: new List<StageChainDefinition> { Def("A", "EDGE", S("CN_MACH", 10)) },
            binds: new List<DemandStageChainBinding>
            {
                Bind(D1, "A", StageChainBindingStatus.ParentEdgeScoped, "EDGE", "EDGE|B1|P|1"),
                Bind(D1, "A", StageChainBindingStatus.ParentEdgeScoped, "EDGE", "EDGE|B1|P|2")
            });

        var (ok, src, _) = Run(req, D1);

        Assert.True(ok);
        Assert.Equal(DemandChainResolver.ChainSource.Binding, src);
    }

    /// <summary>真实缺链：既无绑定、又无旧载体、目录也无 ⇒ 无链（不伪造）。</summary>
    [Fact]
    public void 真实什么都没有_无链不伪造()
    {
        var (ok, _, stages) = Run(Req(), D1);

        Assert.False(ok);
        Assert.Empty(stages);
    }

    /// <summary>
    /// **真实 CYL 形态回归**：把实测五种 Status 的最小例放在**同一请求**里，
    /// 断言判定映射与离线重算一致（764 无链 / 363 有链 的**成因映射**，不是数量复刻）。
    /// </summary>
    [Fact]
    public void 真实CYL五种Status同请求_判定映射与离线重算一致()
    {
        var req = Req(
            defs: new List<StageChainDefinition>
            {
                Def("R", "ROOT", S("CN_MACH", 10), S("CN_SURF", 20)),
                Def("E", "EDGE", S("BJ_MACH", 10), S("BJ_SURF", 20))
            },
            binds: new List<DemandStageChainBinding>
            {
                Bind("d_resolved", "R", StageChainBindingStatus.Resolved),
                Bind("d_edge", "E", StageChainBindingStatus.ParentEdgeScoped, "EDGE"),
                Bind("d_nochain", null, StageChainBindingStatus.NoChain),
                Bind("d_noanchor", null, StageChainBindingStatus.NoAnchor),
                Bind("d_conflict", "R", StageChainBindingStatus.Conflict)
            });

        Assert.True(Run(req, "d_resolved").Ok);
        Assert.True(Run(req, "d_edge").Ok);
        Assert.Equal(DemandChainResolver.ChainSource.BindingNoChain, Run(req, "d_nochain").Src);
        Assert.Equal(DemandChainResolver.ChainSource.BindingNoChain, Run(req, "d_noanchor").Src);
        Assert.Equal(DemandChainResolver.ChainSource.BindingNoChain, Run(req, "d_conflict").Src);
    }
}
