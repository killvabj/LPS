using System;
using System.Collections.Generic;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **0号位 2026-12-15 Phase5 证据补丁：固定正反例（1号位 自建，不改他人测试）。**
///
/// <para>背景：Run 999622 / REPLAY_T 实测失败边 `999745_24512 → 999745_769699`
/// 的 `required=2`、`available=1.9999999999999999999999999999`、`shortfall=1E-28`。
/// 旧格式 `0.####` 把两者都显示成 `2`，读账方无法分辨「真实不足」与「精度残差」。</para>
///
/// <para>本类只验证**证据层**：完整精度与 shortfall 是否如实输出；
/// **不验证、也不改变**比较逻辑、`Tolerance` 与 `IsValid` 判定（0号位 明令不得调整）。</para>
///
/// <para>纯内存合成夹具，不连库、不跑 Solver。</para>
/// </summary>
public sealed class K06Phase5EvidencePrecisionTests
{
    private const string Parent = "P";
    private const string Child = "C";

    private static List<FinalTaskDraft> Tasks() => new()
    {
        new()
        {
            FinalDraftId = "UP", SourceDraftId = Child, MaterialId = 1,
            StageCode = "CN_MACH", OperationCode = "J101", RouteCode = "NC", PathId = 1,
            PlannedStartTime = new DateTime(2027, 1, 14, 12, 0, 0),
            PlannedEndTime = new DateTime(2027, 1, 14, 13, 0, 0), Quantity = 63m
        },
        new()
        {
            FinalDraftId = "DOWN", SourceDraftId = Parent, MaterialId = 2,
            StageCode = "CN_ASSY", OperationCode = "M102", RouteCode = "ASSY", PathId = 1,
            PlannedStartTime = new DateTime(2027, 1, 15, 8, 0, 0),
            PlannedEndTime = new DateTime(2027, 1, 15, 9, 0, 0), Quantity = 2m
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
            Quantity = 2m,
            UOM = string.Empty,
            InheritedPriority = 0,
            DependencyType = "ES",
            LagTime = 0m
        }
    };

    /// <summary>真实实测值：2 − 1E-28（decimal 28 位小数）。</summary>
    private static readonly decimal AlmostTwo = 2m - 0.0000000000000000000000000001m;

    private static List<(string Parent, string Child, decimal Required, decimal Available)> Insufficient(
        decimal required, decimal available) => new() { (Parent, Child, required, available) };

    // ── 正例 1：精度残差必须原样可见，不得被截成 "2" ──────────────────────
    [Fact]
    public void 精度残差_必须输出完整精度与shortfall()
    {
        var msg = PhaseFiveCompression.CheckKnownInsufficientEdgesForTest(
            Insufficient(2m, AlmostTwo), Tasks(), Deps());

        Assert.NotNull(msg);
        Assert.Contains("K06_SHARED_SUPPLY_UNREACHED", msg!, StringComparison.Ordinal);
        // 完整精度：28 个 9，不得被 0.#### 截断
        Assert.Contains("available=1.9999999999999999999999999999", msg!, StringComparison.Ordinal);
        Assert.Contains("required=2", msg!, StringComparison.Ordinal);
        // 新增 shortfall 字段，且为真实差值
        Assert.Contains("shortfall=1E-28", msg!, StringComparison.Ordinal);
        // 不得再出现被截断的 available=2 形态（后接 '|' 即字段边界）
        Assert.DoesNotContain("available=2|", msg!, StringComparison.Ordinal);
    }

    // ── 正例 2：真实数量不足（JS 域形态 944/472）必须给出真实差额 ──────────
    [Fact]
    public void 真实数量不足_shortfall为真实差额()
    {
        var msg = PhaseFiveCompression.CheckKnownInsufficientEdgesForTest(
            Insufficient(944m, 472m), Tasks(), Deps());

        Assert.NotNull(msg);
        Assert.Contains("required=944", msg!, StringComparison.Ordinal);
        Assert.Contains("available=472", msg!, StringComparison.Ordinal);
        Assert.Contains("shortfall=472", msg!, StringComparison.Ordinal);
    }

    // ── 反例 1：该边未被使用（无依赖配对）⇒ 不得判违例 ────────────────────
    [Fact]
    public void 无依赖配对_不判违例_精度改动不得误伤()
    {
        var msg = PhaseFiveCompression.CheckKnownInsufficientEdgesForTest(
            Insufficient(2m, AlmostTwo), Tasks(), new List<FinalTaskPeggingDraft>());

        Assert.Null(msg);
    }

    // ── 反例 2：依赖指向错位（父子对不上）⇒ 不得判违例 ────────────────────
    [Fact]
    public void 依赖配对错位_不判违例()
    {
        var deps = new List<FinalTaskPeggingDraft>
        {
            new()
            {
                UpstreamFinalDraftId = "DOWN",
                DownstreamFinalDraftId = "UP",
                UpstreamMaterialId = 2,
                DownstreamMaterialId = 1,
                Quantity = 2m,
                UOM = string.Empty,
                InheritedPriority = 0,
                DependencyType = "ES",
                LagTime = 0m
            }
        };

        var msg = PhaseFiveCompression.CheckKnownInsufficientEdgesForTest(
            Insufficient(2m, AlmostTwo), Tasks(), deps);

        Assert.Null(msg);
    }

    // ── 反例 3：名单为空 ⇒ 直接不判违例（硬门禁未被放宽） ──────────────────
    [Fact]
    public void 已知不足名单为空_不判违例()
    {
        var msg = PhaseFiveCompression.CheckKnownInsufficientEdgesForTest(
            new List<(string, string, decimal, decimal)>(), Tasks(), Deps());

        Assert.Null(msg);
    }

    // ── 正例 3：判定未被放宽 —— 精度残差仍按原规则判违例 ──────────────────
    //   本例刻意断言「仍判违例」，以证明补丁**没有**偷偷放松硬校验或调整容差。
    [Fact]
    public void 精度残差仍判违例_证明未放松硬校验()
    {
        var msg = PhaseFiveCompression.CheckKnownInsufficientEdgesForTest(
            Insufficient(2m, AlmostTwo), Tasks(), Deps());

        Assert.NotNull(msg);
        Assert.Contains("不得按 upEnd 静默放行", msg!, StringComparison.Ordinal);
    }
}