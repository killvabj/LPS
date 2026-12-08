using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Scheduling.Solvers;
using LPS.APS.Shared.Models;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **K07 适配器：多资源 × 多候选 × 两侧 Setup × 跨窗逐片精确复核**（v1.31 §6）。
///
/// <para>钉住四件事：</para>
/// <list type="number">
///   <item>`LocateVerified` 支持多资源、每资源多候选，且逐候选做精确 ticks 复核；</item>
///   <item>两侧 Setup **逐候选**评价，不共用第一个候选的邻接；</item>
///   <item>跨窗候选按**每个实际使用片**复核，不再只核单窗；</item>
///   <item>邻接产品未知 ⇒ `SetupUnverified`，不返回 `Legal`。</item>
/// </list>
/// <para>纯内存，不连库。</para>
/// </summary>
public class K07AdapterCandidatesTests
{
    private static readonly DateTime D0 = new(2026, 12, 1, 0, 0, 0);
    private const int Dept = 100;
    private const string Stage = "STAGE1";
    private const string Op = "OP10";

    private static TimeWindow W(double fromHour, double toHour)
        => new(D0.AddHours(fromHour), D0.AddHours(toHour));

    private static SlotOccupancyEntry Occ(
        double fromHour, double toHour, int? materialId, string? taskId = null)
        => new() { Window = W(fromHour, toHour), MaterialId = materialId, TaskId = taskId };

    private static SlotSetupContext Ctx(
        int toMaterial,
        Dictionary<SetupOptimizer.SetupExactKey, decimal>? exact = null,
        Dictionary<SetupOptimizer.SetupDefaultKey, decimal>? def = null)
        => new()
        {
            OperationCode = Op,
            ProductionDepartmentId = Dept,
            StageCode = Stage,
            ToMaterialId = toMaterial,
            ExactRules = exact ?? new Dictionary<SetupOptimizer.SetupExactKey, decimal>(),
            DefaultRules = def ?? new Dictionary<SetupOptimizer.SetupDefaultKey, decimal>()
        };

    // ── ① 多资源 × 每资源多候选：各自返回，不被单资源/单候选截断 ──
    [Fact]
    public void 多资源多候选_各自返回并精确复核()
    {
        var calendars = new Dictionary<int, List<TimeWindow>>
        {
            [1] = new() { W(0, 10) },
            [2] = new() { W(0, 10) }
        };
        var occupancy = new Dictionary<int, List<SlotOccupancyEntry>>
        {
            // 每台资源切出两个空闲片：0–4、5–10
            [1] = new() { Occ(4, 5, 9) },
            [2] = new() { Occ(4, 5, 9) }
        };

        var request = new SlotRequest
        {
            DurationHours = 2m,
            ResourceIds = new[] { 1, 2 },
            EarliestStart = D0,
            Direction = SlotDirection.Forward,
            MaxCandidatesPerResource = 2
        };

        var result = K07SlotAdapter.LocateVerified(request, calendars, occupancy);

        Assert.Equal(2, result.PerResource.Count);
        Assert.All(result.PerResource, r =>
        {
            Assert.Equal(SlotOutcome.Legal, r.Outcome);
            Assert.Equal(2, r.Candidates.Count);          // 两个空闲片各一个
            Assert.Equal(D0, r.Candidates[0].Start);
            Assert.Equal(D0.AddHours(5), r.Candidates[1].Start);
        });
    }

    // ── ①b 生产入口：freeStart 不含 Setup，且与原位复算一致 ──
    [Fact]
    public void 生产入口_adapter找槽_freeStart不含Setup且复算一致()
    {
        var constraints = new ConstraintContext();
        constraints.ResourceCalendars[1] = new List<TimeWindow> { W(0, 24) };
        constraints.SetupExactRules = new Dictionary<SetupOptimizer.SetupExactKey, decimal>
        {
            [new(Dept, Stage, Op, 1, 1, 2)] = 60m   // 产品1 → 本产品2：60min
        };

        var entries = new List<SlotOccupancyEntry> { Occ(0, 8, 1, "T1") };

        var found = SetupOptimizer.FindSlotWithAdapter(
            D0.AddHours(8), TimeSpan.FromHours(1), 1, Op, Dept, Stage, 2, constraints, entries);

        Assert.NotNull(found);
        // 原语候选 Start = 8:00 + 60min = 9:00（含前侧 Setup）⇒ freeStart = 8:00。
        Assert.Equal(D0.AddHours(8), found!.Value.Slot.Start);
        Assert.Equal(D0.AddHours(10), found.Value.Slot.End);
        Assert.Equal(60m, found.Value.SetupMinutes);
        Assert.Equal(SetupOptimizer.SetupOutcome.ExactHit, found.Value.Resolution.Outcome);
    }

    // ── ② 两侧 Setup 逐候选评价：不同邻接给出不同 Setup，不共用第一个候选的值 ──
    [Fact]
    public void 两侧Setup_逐候选评价_不共用第一个候选()
    {
        var exact = new Dictionary<SetupOptimizer.SetupExactKey, decimal>
        {
            [new(Dept, Stage, Op, 1, 1, 2)] = 60m,   // 产品1 → 本产品2：60min
            [new(Dept, Stage, Op, 1, 3, 2)] = 15m,   // 产品3 → 本产品2：15min
            [new(Dept, Stage, Op, 1, 2, 3)] = 30m,   // 本产品2 → 后继3：30min
            [new(Dept, Stage, Op, 1, 2, 4)] = 0m     // 本产品2 → 后继4：0
        };

        // 资源1：0–8(产品1)、12–13(产品3)、20–21(产品4)
        // 空闲片：8–12、13–20；两个候选：
        //   A：前 60min ⇒ 加工 9:00–10:00；后 30min，后继 12:00 可容纳
        //   B：前 15min ⇒ 加工 13:15–14:15；后 0
        var occupancy = new Dictionary<int, List<SlotOccupancyEntry>>
        {
            [1] = new()
            {
                Occ(0, 8, 1, "T1"),
                Occ(12, 13, 3, "T2"),
                Occ(20, 21, 4, "T3")
            }
        };

        var request = new SlotRequest
        {
            DurationHours = 1m,
            ResourceIds = new[] { 1 },
            EarliestStart = D0.AddHours(8),
            Direction = SlotDirection.Forward,
            MaxCandidatesPerResource = 2
        };

        var result = K07SlotAdapter.LocateVerified(
            request,
            new Dictionary<int, List<TimeWindow>> { [1] = new() { W(0, 24) } },
            occupancy,
            Ctx(toMaterial: 2, exact: exact));

        var res = Assert.Single(result.PerResource);
        Assert.Equal(SlotOutcome.Legal, res.Outcome);
        Assert.Equal(2, res.Candidates.Count);

        var a = res.Candidates[0];
        Assert.Equal(D0.AddHours(9), a.Start);       // 8:00 + 前侧 60min
        Assert.Equal(60m, a.SetupBeforeMinutes);
        Assert.Equal(30m, a.SetupAfterMinutes);

        var b = res.Candidates[1];
        Assert.Equal(D0.AddHours(13.25), b.Start);   // 13:00 + 前侧 15min
        Assert.Equal(15m, b.SetupBeforeMinutes);
        Assert.Equal(0m, b.SetupAfterMinutes);
    }

    // ── ③ 跨窗候选：按每个实际使用片精确复核（不再只核单窗）──
    [Fact]
    public void 跨窗候选_逐片精确复核后合法()
    {
        var outcome = K07SlotAdapter.LocateForward(
            earliestStart: D0.AddHours(8),
            duration: TimeSpan.FromHours(3),
            resourceId: 1,
            calendar: new List<TimeWindow> { W(8, 10), W(11, 13) },
            occupancy: null,
            allowCrossWindow: true);

        Assert.True(outcome.Legal, outcome.Evidence);
        Assert.Equal(D0.AddHours(8), outcome.Slot!.Value.Start);
        // 实际用 8–10（2h）+ 11–12（1h）⇒ 跨窗终点 12:00，不是 Start+3h 的 11:00。
        Assert.Equal(D0.AddHours(12), outcome.Slot.Value.End);
    }

    // ── ③b 倒排：给定窗被占 ⇒ 往前找**最晚**合法槽（不再直接判不可行）──
    [Fact]
    public void 倒排_给定窗被占_往前找最晚合法槽()
    {
        var calendar = new List<TimeWindow> { W(0, 10) };
        var occupancy = new List<TimeWindow> { W(2, 6), W(8, 10) };

        var outcome = K07SlotAdapter.LocateBackward(
            latestEnd: D0.AddHours(10),
            duration: TimeSpan.FromHours(2),
            earliestAllowed: D0,
            resourceId: 1,
            calendar: calendar,
            occupancy: occupancy);

        Assert.True(outcome.Legal, outcome.Evidence);
        Assert.Equal(D0.AddHours(6), outcome.Slot!.Value.Start);   // 空闲片 [6,8] 是唯一够长且最晚的
        Assert.Equal(D0.AddHours(8), outcome.Slot.Value.End);
    }

    // ── ③c 倒排：下界之内没有够长的空闲片 ⇒ 不返回 Legal（不越界、不跨窗）──
    [Fact]
    public void 倒排_下界内无空档_不返回Legal()
    {
        var outcome = K07SlotAdapter.LocateBackward(
            latestEnd: D0.AddHours(10),
            duration: TimeSpan.FromHours(2),
            earliestAllowed: D0.AddHours(5),
            resourceId: 1,
            calendar: new List<TimeWindow> { W(0, 10) },
            occupancy: new List<TimeWindow> { W(6, 10) });

        Assert.False(outcome.Legal);
        Assert.Null(outcome.Slot);
    }

    // ── ③d 后侧 Setup 顶到后继 ⇒ 该候选不合法（不是「先落再改」）──
    [Fact]
    public void 后侧Setup与后继冲突_不返回Legal()
    {
        var exact = new Dictionary<SetupOptimizer.SetupExactKey, decimal>
        {
            [new(Dept, Stage, Op, 1, 2, 3)] = 60m   // 本产品2 → 后继产品3：60min
        };

        // 日历只到 10:00；候选 [8:00,10:00]，后侧 Setup [10:00,11:00] 顶到后继块 [10:00,11:00]。
        var outcome = K07SlotAdapter.LocateForward(
            earliestStart: D0.AddHours(8),
            duration: TimeSpan.FromHours(2),
            resourceId: 1,
            calendar: new List<TimeWindow> { W(0, 10) },
            occupancy: null,
            occupancyEntries: new List<SlotOccupancyEntry>
            {
                Occ(0, 8, 1, "T1"),
                Occ(10, 11, 3, "T2")
            },
            setup: Ctx(toMaterial: 2, exact: exact));

        Assert.False(outcome.Legal);
        Assert.Null(outcome.Slot);
    }

    // ── ③e 后继留出后侧 Setup 空间 ⇒ 合法，且后侧分钟数如实回传 ──
    [Fact]
    public void 后继留出空间_合法且回传后侧Setup()
    {
        var exact = new Dictionary<SetupOptimizer.SetupExactKey, decimal>
        {
            [new(Dept, Stage, Op, 1, 2, 3)] = 60m
        };

        // 后继块推到 [12:00,13:00]；候选 [8:00,10:00] 的后侧 Setup [10:00,11:00] 不冲突。
        var outcome = K07SlotAdapter.LocateForward(
            earliestStart: D0.AddHours(8),
            duration: TimeSpan.FromHours(2),
            resourceId: 1,
            calendar: new List<TimeWindow> { W(0, 24) },
            occupancy: null,
            occupancyEntries: new List<SlotOccupancyEntry>
            {
                Occ(0, 8, 1, "T1"),
                Occ(12, 13, 3, "T2")
            },
            setup: Ctx(toMaterial: 2, exact: exact));

        Assert.True(outcome.Legal, outcome.Evidence);
        Assert.Equal(D0.AddHours(8), outcome.Slot!.Value.Start);
        Assert.Equal(0m, outcome.SetupBeforeMinutes);   // 1→2 无规则 ⇒ 默认 0（无 DEFAULT）
        Assert.Equal(60m, outcome.SetupAfterMinutes);
    }

    // ── ④ 前侧邻接产品未知 ⇒ SetupUnverified，不返回 Legal ──
    [Fact]
    public void 邻接产品未知_不返回Legal()
    {
        var outcome = K07SlotAdapter.LocateForward(
            earliestStart: D0.AddHours(8),
            duration: TimeSpan.FromHours(2),
            resourceId: 1,
            calendar: new List<TimeWindow> { W(0, 20) },
            occupancy: null,
            occupancyEntries: new List<SlotOccupancyEntry> { Occ(0, 8, null, "T?") },
            setup: Ctx(toMaterial: 2));

        Assert.Equal(SlotOutcome.SetupUnverified, outcome.Outcome);
        Assert.Null(outcome.Slot);
        Assert.False(outcome.Legal);
    }

    // ── ⑤ 倒排多候选的接入用例：给定窗合法时**保持原窗**（不把既有落点改早）──
    [Fact]
    public void 倒排_给定窗合法时保持原窗()
    {
        // 直接钉住接入口径：旧判据合法 ⇒ 走「原窗口」分支（见 P2 `FindBackwardSlot`），
        // 原语倒排只在旧判据不合法时补找。
        // 生产入口以 `SolveAsync` 的倒排用例覆盖（K07AdapterSolveTests ⑤），此处只钉原语本身。
        var outcome = K07SlotAdapter.LocateBackward(
            latestEnd: D0.AddHours(4),
            duration: TimeSpan.FromHours(1),
            earliestAllowed: D0,
            resourceId: 1,
            calendar: new List<TimeWindow> { W(0, 10) },
            occupancy: null);

        Assert.True(outcome.Legal, outcome.Evidence);
        Assert.Equal(D0.AddHours(3), outcome.Slot!.Value.Start);   // 紧贴 latestEnd 的最晚合法槽
        Assert.Equal(D0.AddHours(4), outcome.Slot.Value.End);
    }
}
