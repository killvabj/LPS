using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Scheduling.Solvers;
using LPS.APS.Shared.Models;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **K07 两侧 Setup 重评价 + 锚点两侧方向**（0号位 执行函 v2.7 §3.2）。
///
/// <para>验的是统一原语的两项能力：</para>
/// <list type="number">
///   <item>插入位置的前后两侧 Setup 分别按 EXACT/DEFAULT 规则重评价（产品未知不判定）；</item>
///   <item>把两侧 Setup 计入时长后有界迭代收敛（<c>SetupIncludedInDuration=true</c>）；</item>
///   <item>锚点两侧方向（正排 + 倒排）对称给出候选。</item>
/// </list>
///
/// <para>纯内存，不连库。</para>
/// </summary>
public class SlotSearchSetupTests
{
    private static readonly DateTime D0 = new(2026, 12, 1, 0, 0, 0);

    private const int Dept = 100;
    private const int Res = 1;
    private const string Stage = "STAGE1";
    private const string Op = "OP10";

    private static TimeWindow W(double fromHour, double toHour)
        => new(D0.AddHours(fromHour), D0.AddHours(toHour));

    private static SlotOccupancyEntry Occ(double fromHour, double toHour, int? materialId, string? taskId = null)
        => new()
        {
            Window = W(fromHour, toHour),
            MaterialId = materialId,
            TaskId = taskId
        };

    private static SlotSetupContext Ctx(
        int toMaterial = 2,
        int? dept = Dept,
        Dictionary<SetupOptimizer.SetupExactKey, decimal>? exact = null,
        Dictionary<SetupOptimizer.SetupDefaultKey, decimal>? def = null)
        => new()
        {
            OperationCode = Op,
            ProductionDepartmentId = dept,
            StageCode = Stage,
            ToMaterialId = toMaterial,
            ExactRules = exact ?? new Dictionary<SetupOptimizer.SetupExactKey, decimal>(),
            DefaultRules = def ?? new Dictionary<SetupOptimizer.SetupDefaultKey, decimal>()
        };

    // ── ① 前侧 EXACT 命中：上一产品 1 → 本产品 2 = 60 分钟 ──
    [Fact]
    public void 前侧Setup_命中EXACT()
    {
        var exact = new Dictionary<SetupOptimizer.SetupExactKey, decimal>
        {
            [new(Dept, Stage, Op, Res, 1, 2)] = 60m
        };

        var r = SlotSearch.FindSlots(
            new SlotRequest { DurationHours = 2m, ResourceIds = new[] { Res }, EarliestStart = D0.AddHours(8) },
            new Dictionary<int, List<TimeWindow>> { [Res] = new() { W(0, 20) } },
            new Dictionary<int, List<SlotOccupancyEntry>> { [Res] = new() { Occ(0, 8, 1, "T1") } },
            Ctx(exact: exact));

        var c = Assert.Single(Assert.Single(r.PerResource).Candidates);
        Assert.True(c.SetupEvaluated);
        Assert.Equal(60m, c.SetupBeforeMinutes);
        Assert.Equal("T1", c.PreviousTaskId);
        // 后侧无邻接 ⇒ 不判定
        Assert.Null(c.SetupAfterMinutes);
        Assert.Contains("NEXT_MATERIAL_UNKNOWN", c.SetupAfterTrace);
    }

    // ── ② 后侧 DEFAULT 命中：本产品 2 → 下一产品 3 = 30 分钟 ──
    [Fact]
    public void 后侧Setup_命中DEFAULT()
    {
        var def = new Dictionary<SetupOptimizer.SetupDefaultKey, decimal>
        {
            [new(Dept, Stage, Op, Res)] = 30m
        };

        var r = SlotSearch.FindSlots(
            new SlotRequest { DurationHours = 2m, ResourceIds = new[] { Res }, EarliestStart = D0.AddHours(8) },
            new Dictionary<int, List<TimeWindow>> { [Res] = new() { W(0, 20) } },
            new Dictionary<int, List<SlotOccupancyEntry>> { [Res] = new() { Occ(12, 20, 3, "T2") } },
            Ctx(def: def));

        var c = Assert.Single(Assert.Single(r.PerResource).Candidates);
        Assert.Equal(0m, c.SetupBeforeMinutes);      // 无前邻 ⇒ InitialState 0
        Assert.Equal(30m, c.SetupAfterMinutes);
        Assert.Equal("T2", c.NextTaskId);
    }

    // ── ③ 两侧 Setup 计入时长 ⇒ 有界迭代收敛 ──
    [Fact]
    public void 两侧Setup计入时长_有界迭代收敛()
    {
        var exact = new Dictionary<SetupOptimizer.SetupExactKey, decimal>
        {
            [new(Dept, Stage, Op, Res, 1, 2)] = 60m
        };
        var def = new Dictionary<SetupOptimizer.SetupDefaultKey, decimal>
        {
            [new(Dept, Stage, Op, Res)] = 30m
        };

        // 需求 2h + 前 60min + 后 30min = 3.5h ⇒ 候选应 8:00–11:30
        var r = SlotSearch.FindSlots(
            new SlotRequest { DurationHours = 2m, ResourceIds = new[] { Res }, EarliestStart = D0.AddHours(8) },
            new Dictionary<int, List<TimeWindow>> { [Res] = new() { W(0, 20) } },
            new Dictionary<int, List<SlotOccupancyEntry>>
            {
                [Res] = new() { Occ(0, 8, 1, "T1"), Occ(12, 20, 3, "T2") }
            },
            Ctx(exact: exact, def: def));

        var c = Assert.Single(Assert.Single(r.PerResource).Candidates);
        Assert.True(c.SetupIncludedInDuration, "两侧 Setup 应计入时长并收敛");
        Assert.Equal(D0.AddHours(8), c.Start);
        Assert.Equal(D0.AddHours(11.5), c.End);    // 8 + 3.5h
        Assert.Equal(60m, c.SetupBeforeMinutes);
        Assert.Equal(30m, c.SetupAfterMinutes);
    }

    // ── ④ 后侧产品未知 ⇒ 该侧不判定，不冒充 0 ──
    [Fact]
    public void 后侧产品未知_不判定()
    {
        var r = SlotSearch.FindSlots(
            new SlotRequest { DurationHours = 2m, ResourceIds = new[] { Res }, EarliestStart = D0.AddHours(8) },
            new Dictionary<int, List<TimeWindow>> { [Res] = new() { W(0, 20) } },
            new Dictionary<int, List<SlotOccupancyEntry>> { [Res] = new() { Occ(12, 20, null) } },
            Ctx());

        var c = Assert.Single(Assert.Single(r.PerResource).Candidates);
        Assert.Null(c.SetupAfterMinutes);
    }

    // ── ⑤ 部门缺失 ⇒ SourceUnavailable（0 分钟但不是「可信 0」） ──
    [Fact]
    public void 部门缺失_来源不可用()
    {
        var r = SlotSearch.FindSlots(
            new SlotRequest { DurationHours = 2m, ResourceIds = new[] { Res }, EarliestStart = D0.AddHours(8) },
            new Dictionary<int, List<TimeWindow>> { [Res] = new() { W(0, 20) } },
            new Dictionary<int, List<SlotOccupancyEntry>> { [Res] = new() { Occ(0, 8, 1) } },
            Ctx(dept: null));

        var c = Assert.Single(Assert.Single(r.PerResource).Candidates);
        Assert.Equal(0m, c.SetupBeforeMinutes);
        Assert.Contains("SourceUnavailable", c.SetupBeforeTrace);
    }

    // ── ⑥ 锚点两侧：正排与倒排各给候选 ──
    [Fact]
    public void 锚点两侧_正倒对称给候选()
    {
        var r = SlotSearch.FindSlots(
            new SlotRequest
            {
                DurationHours = 2m,
                ResourceIds = new[] { Res },
                EarliestStart = D0,
                LatestEnd = D0.AddHours(24),
                Direction = SlotDirection.AnchorBothSides,
                MaxCandidatesPerResource = 2
            },
            new Dictionary<int, List<TimeWindow>> { [Res] = new() { W(0, 24) } },
            new Dictionary<int, List<SlotOccupancyEntry>> { [Res] = new() },
            setup: null);

        var res = Assert.Single(r.PerResource);
        Assert.Equal(SlotOutcome.Legal, res.Outcome);
        Assert.Equal(2, res.Candidates.Count);
        Assert.Equal(D0, res.Candidates[0].Start);                    // 正排最早
        Assert.Equal(D0.AddHours(22), res.Candidates[1].Start);       // 倒排最晚
    }

    // ── ⑦ 无 Setup 上下文时行为不变（不评价，不填 Setup 字段） ──
    [Fact]
    public void 无Setup上下文_不评价()
    {
        var r = SlotSearch.FindSlots(
            new SlotRequest { DurationHours = 2m, ResourceIds = new[] { Res }, EarliestStart = D0.AddHours(8) },
            new Dictionary<int, List<TimeWindow>> { [Res] = new() { W(0, 20) } },
            new Dictionary<int, List<SlotOccupancyEntry>> { [Res] = new() { Occ(0, 8, 1, "T1") } },
            setup: null,
            previousTaskOf: _ => "T1",
            nextTaskOf: _ => null);

        var c = Assert.Single(Assert.Single(r.PerResource).Candidates);
        Assert.False(c.SetupEvaluated);
        Assert.Null(c.SetupBeforeMinutes);
        Assert.Equal("T1", c.PreviousTaskId);
    }
}
