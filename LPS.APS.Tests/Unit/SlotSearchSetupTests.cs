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
///   <item>两侧 Setup **逐候选**评价：前侧在本候选前留空间，后侧归后继占用，不并入本 Task 工时；</item>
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
        // v1.31 §6：确实没有后继 ⇒ 后侧不产生 Setup（0），与「产品未知」区分。
        Assert.Equal(0m, c.SetupAfterMinutes);
        Assert.Contains("NO_SUCCESSOR", c.SetupAfterTrace);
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

    // ── ③ 两侧 Setup 逐候选评价：前侧在本候选前留空间，后侧归后继占用（不进本 Task 工时）──
    [Fact]
    public void 两侧Setup逐候选评价_前侧留空间_后侧归后继()
    {
        var exact = new Dictionary<SetupOptimizer.SetupExactKey, decimal>
        {
            [new(Dept, Stage, Op, Res, 1, 2)] = 60m
        };
        var def = new Dictionary<SetupOptimizer.SetupDefaultKey, decimal>
        {
            [new(Dept, Stage, Op, Res)] = 30m
        };

        // 需求 2h；前邻 0–8（产品1），后邻 12–20（产品3）。
        // 前侧 60min 必须在 8:00 之后留出 ⇒ 加工 9:00–11:00；后侧 30min 属后继，11:30 ≤ 12:00 合法。
        var r = SlotSearch.FindSlots(
            new SlotRequest { DurationHours = 2m, ResourceIds = new[] { Res }, EarliestStart = D0.AddHours(8) },
            new Dictionary<int, List<TimeWindow>> { [Res] = new() { W(0, 20) } },
            new Dictionary<int, List<SlotOccupancyEntry>>
            {
                [Res] = new() { Occ(0, 8, 1, "T1"), Occ(12, 20, 3, "T2") }
            },
            Ctx(exact: exact, def: def));

        var c = Assert.Single(Assert.Single(r.PerResource).Candidates);
        Assert.True(c.SetupIncludedInDuration, "两侧 Setup 均已评价并留出合法空间");
        Assert.Equal(D0.AddHours(9), c.Start);     // 8:00 + 前侧 60min
        Assert.Equal(D0.AddHours(11), c.End);      // 纯加工 2h（后侧 30min 不计入本 Task）
        Assert.Equal(60m, c.SetupBeforeMinutes);
        Assert.Equal(30m, c.SetupAfterMinutes);
    }

    // ── ④ 后侧产品未知 ⇒ 不可证，不提交为合法、不冒充 0 ──
    [Fact]
    public void 后侧产品未知_不提交为合法()
    {
        var r = SlotSearch.FindSlots(
            new SlotRequest { DurationHours = 2m, ResourceIds = new[] { Res }, EarliestStart = D0.AddHours(8) },
            new Dictionary<int, List<TimeWindow>> { [Res] = new() { W(0, 20) } },
            new Dictionary<int, List<SlotOccupancyEntry>> { [Res] = new() { Occ(12, 20, null) } },
            Ctx());

        var res = Assert.Single(r.PerResource);
        Assert.Equal(SlotOutcome.SetupUnverified, res.Outcome);
        Assert.Empty(res.Candidates);
    }

    // ── ④b 前侧有占用但产品未知 ⇒ 不得当作 InitialState=0 ──
    [Fact]
    public void 前侧产品未知_不当作InitialState()
    {
        var r = SlotSearch.FindSlots(
            new SlotRequest { DurationHours = 2m, ResourceIds = new[] { Res }, EarliestStart = D0.AddHours(8) },
            new Dictionary<int, List<TimeWindow>> { [Res] = new() { W(0, 20) } },
            new Dictionary<int, List<SlotOccupancyEntry>> { [Res] = new() { Occ(0, 8, null, "T1") } },
            Ctx());

        var res = Assert.Single(r.PerResource);
        Assert.Equal(SlotOutcome.SetupUnverified, res.Outcome);
        Assert.Empty(res.Candidates);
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

    // ── ⑥b 多空档 + MaxCandidates=1：正/倒各自保留候选，正向占满不得截掉倒排晚槽 ──
    [Fact]
    public void 锚点两侧_多空档_正向占满不截倒排()
    {
        var r = SlotSearch.FindSlots(
            new SlotRequest
            {
                DurationHours = 2m,
                ResourceIds = new[] { Res },
                EarliestStart = D0,
                LatestEnd = D0.AddHours(24),
                Direction = SlotDirection.AnchorBothSides,
                MaxCandidatesPerResource = 1
            },
            new Dictionary<int, List<TimeWindow>> { [Res] = new() { W(0, 24) } },
            new Dictionary<int, List<SlotOccupancyEntry>>
            {
                // 两段占用切出三个空闲片：0–4、5–19、20–24
                [Res] = new() { Occ(4, 5, 1), Occ(19, 20, 1) }
            },
            setup: null);

        var res = Assert.Single(r.PerResource);
        Assert.Equal(SlotOutcome.Legal, res.Outcome);
        Assert.Equal(2, res.Candidates.Count);       // 正 1 + 倒 1
        Assert.Equal(D0, res.Candidates[0].Start);   // 正向最早空档
        Assert.Equal(D0.AddHours(22), res.Candidates[1].Start);  // 倒排最晚空档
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
