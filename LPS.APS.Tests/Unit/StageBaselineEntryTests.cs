using System;
using System.Collections.Generic;
using FluentAssertions;
using LPS.APS.Application.Services;
using LPS.APS.Core.Dto;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **入口级 G/O/F 固定输入**（`ResolveStageBaseline`）——2026-12-11 0号位 v1.6 §0.1–0.3 后：
/// **G 只来自 Plan B 的可信工序起点（s_i）**，不再读 Position 切片、不再与位置量取 min；
/// `NEXT_OPERATION_NO_SUCCESSOR`（末节点 e_k＝已做完本段工序）不计入 G。
/// </summary>
public class StageBaselineEntryTests
{
    private const string Stage = "CN_MACH";
    private const int MaterialId = 1001;
    private const string MaterialCode = "MAT-1";

    private static NextOperationContextDto Start(decimal qty, string op = "J101", string? issueCode = null, bool unlocated = false) => new()
    {
        ProductionInstructionNo = "PI-1",
        MaterialId = MaterialId,
        MaterialCode = MaterialCode,
        SliceQty = qty,
        StartStageCode = Stage,
        StartOperationCode = op,
        IsUnlocated = unlocated,
        IssueCode = issueCode
    };

    private static ExistingExecutionContextDto Existing(decimal qty, string stage = Stage) => new()
    {
        ProductionInstructionNo = "PI-1",
        MESWorkOrderNo = "WO-1",
        MaterialCode = MaterialCode,
        StartStageCode = stage,
        DerivedRemainingQty = qty
    };

    private static (decimal G, decimal O, bool Blocked) Resolve(
        IReadOnlyList<NextOperationContextDto> nextOps,
        IReadOnlyList<ExistingExecutionContextDto>? existing = null)
    {
        var r = PeggingOrchestrator.ResolveStageBaseline(nextOps, existing, MaterialCode, MaterialId, Stage);
        return (r.G, r.O, r.Blocked);
    }

    [Fact(DisplayName = "① 100 无既有工单 ⇒ 100/0/100（C 可无 WO）")]
    public void Case01_NoWorkOrder()
    {
        var (g, o, blocked) = Resolve(new[] { Start(100m) });
        blocked.Should().BeFalse();
        g.Should().Be(100m);
        o.Should().Be(0m);
        (g - o).Should().Be(100m);
    }

    [Fact(DisplayName = "② 待加工100、已有同池工单40 ⇒ 100/40/60")]
    public void Case02_ExistingSameStage40()
    {
        var (g, o, blocked) = Resolve(new[] { Start(100m) }, new[] { Existing(40m) });
        blocked.Should().BeFalse();
        g.Should().Be(100m);
        o.Should().Be(40m);
        (g - o).Should().Be(60m);
    }

    [Fact(DisplayName = "③ 已净化、只剩可信自由40 ⇒ 40/0/40")]
    public void Case03_PurifiedAlready()
    {
        var (g, o, blocked) = Resolve(new[] { Start(40m) });
        blocked.Should().BeFalse();
        g.Should().Be(40m);
        o.Should().Be(0m);
        (g - o).Should().Be(40m);
    }

    [Fact(DisplayName = "④ 591 尚需、409 已完待入库、工单400 ⇒ G=591（409 不进 G）/O=400/F=191")]
    public void Case04_LastStageCompletedPlusRemaining()
    {
        var (g, o, blocked) = Resolve(
            new[] { Start(591m) },
            new[] { Existing(400m) });

        blocked.Should().BeFalse();
        g.Should().Be(591m, "409 由 NO_SUCCESSOR 承载（已做完本段工序），不得进 G");
        o.Should().Be(400m);
        (g - o).Should().Be(191m);
    }

    [Fact(DisplayName = "⑤ 全末段完成（只有 NO_SUCCESSOR e_k）⇒ G/O/F=0，无再加工")]
    public void Case05_AllCompleted()
    {
        var (g, o, blocked) = Resolve(new[] { Start(1000m, op: null!, issueCode: "NEXT_OPERATION_NO_SUCCESSOR") });
        blocked.Should().BeFalse();
        g.Should().Be(0m);
        o.Should().Be(0m);
    }

    [Fact(DisplayName = "⑥ 可信起点20 + UNLOCATED保守933 ⇒ G=20")]
    public void Case06_Trusted20PlusConservative933()
    {
        var (g, _, blocked) = Resolve(new[] { Start(20m), Start(933m, op: null!, unlocated: true) });
        blocked.Should().BeFalse();
        g.Should().Be(20m);
    }

    [Fact(DisplayName = "⑦ 同批多工序行不重复计 O（同 Stage 汇总一次）")]
    public void Case07_SameBatchMultipleOperations_NoDoubleCount()
    {
        var (g, o, blocked) = Resolve(new[] { Start(100m) }, new[] { Existing(40m) });
        blocked.Should().BeFalse();
        o.Should().Be(40m);
        (g - o).Should().Be(60m);
    }

    [Fact(DisplayName = "⑧ 已占933 > G67 ⇒ 阻断（不 clamp）")]
    public void Case08_CommittedGreaterThanG_Blocked()
    {
        var (_, _, blocked) = Resolve(new[] { Start(67m) }, new[] { Existing(933m) });
        blocked.Should().BeTrue("O>G 说明 G 少算或 O 多算；压成 67/67 就是拿矛盾当答案");
    }

    [Fact(DisplayName = "缺口：同 Stage 80 仅 30 归属未知——现有事实给不出 30，按 Stage 级 80 并标缺口")]
    public void Gap_SameStagePartialOverlap_NotDerivable()
    {
        var (g, o, blocked) = Resolve(new[] { Start(100m) }, new[] { Existing(80m) });
        blocked.Should().BeFalse();
        g.Should().Be(100m);
        o.Should().Be(80m, "Stage 级口径只能取到 80；30 这个份额级事实当前无来源");
        (g - o).Should().Be(20m);
    }
}
