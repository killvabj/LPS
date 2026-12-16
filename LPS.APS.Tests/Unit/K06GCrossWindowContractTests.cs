using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Scheduling.Solvers;
using LPS.APS.Shared.Models;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **2026-12-16 G 跨窗契约固定例（1号位 自建，不改他人测试）——直接驱动生产函数。**
///
/// <para>v1.9 §1 G：「1893 单窗真 U，正常合法跨窗；**同一资源/批、WORK、占用/锁、Setup、正倒排**；
/// **不调整真实批 Min、日历**」。</para>
///
/// <para>**既有覆盖（复用，不重造）**：`CrossWindowSlotLocatorTests` F1–F6 ＋ PV195 端到端
/// （正排累计、闸门、跳过占用、日历走完、不改调用方占用列表、占用块不被套进连续段）；
/// `K07CrossWindowRescueTests` 3 例（P4 正排跨窗救下、Both 模式、累计也不够不得强行落位）；
/// `SlotSearchOracleAgreementTests` / `SlotSearchSetupTests` / `CalendarSlotLocatorTests` 等。</para>
///
/// <para>**本类只补 G 点名而既有未显式覆盖的契约缺口**：Setup 计入有效占用、
/// 不改调用方**日历**列表、窗间空档不算有效分钟、占用挤满仍如实排不下（**设计边界，见下**）、
/// 空/非正输入、以及**倒排不跨窗**这一 2026-10-29 定稿事实。</para>
///
/// <para>⚠ **两项设计边界如实登记，本轮不自行改（属核心算法，须 0 批准）**：
/// ① **内层闸门**＝「时长必须长于该资源任何一个日历窗」⇒ **成因②（窗够长但被占满）永远拿不到跨窗兜底**，
///    仍如实排不下。既有 F2 已把此闸门钉为**刻意收窄**（防偷偷扩大行为面）。
/// ② **倒排没有跨窗**（2026-10-29 定稿）：倒排侧无「最后兜底」落点，未排需求一律由 P4 **正排**修复；
///    在倒排挂跨窗会是**永不生效的死分支**（死分支比不做更坏）。
/// 本类把这两条**钉住现状**并在验收表列为待 0 明确项，不擅自放宽。</para>
///
/// <para>纯内存夹具，不连库、不跑批、不落盘。</para>
/// </summary>
public sealed class K06GCrossWindowContractTests
{
    private static readonly DateTime Day = new(2027, 1, 11);   // 周一

    private static DateTime At(int minutes) => Day.AddMinutes(minutes);

    private static TimeWindow W(int fromMinute, int toMinute) => new(At(fromMinute), At(toMinute));

    /// <summary>两个 300 分钟 WORK 窗：[08:00,13:00] 与 [14:00,19:00]，中间空 60 分钟。</summary>
    private static List<TimeWindow> TwoLongWindows() => new() { W(480, 780), W(840, 1140) };

    /// <summary>两个 60 分钟窗：[08:00,09:00] 与 [10:00,11:00]，中间空 60 分钟。</summary>
    private static List<TimeWindow> TwoShortWindows() => new() { W(480, 540), W(600, 660) };

    // ══════════════════════════════════════════════════════════
    // ① Setup 与有效占用口径
    // ══════════════════════════════════════════════════════════

    /// <summary>
    /// **Setup 计入有效占用**：duration 传「加工 + Setup」⇒ 累计按该总长推进，
    /// 完成点相应后移（不得只按加工时长算而把 Setup 漏在窗外）。
    /// </summary>
    [Fact]
    public void Setup计入有效占用_完成点按加工加Setup推进()
    {
        // 两窗各 300 ⇒ 总可用 600。加工 400 + Setup 120 = 520（>最长窗 300 且 ≤600）⇒ 跨窗
        var withSetup = CrossWindowSlotLocator.Locate(
            TwoLongWindows(), At(480), TimeSpan.FromMinutes(520), null);
        // 只算加工 400
        var processOnly = CrossWindowSlotLocator.Locate(
            TwoLongWindows(), At(480), TimeSpan.FromMinutes(400), null);

        Assert.NotNull(withSetup);
        Assert.NotNull(processOnly);
        var ws = withSetup!.Value;
        var po = processOnly!.Value;
        Assert.True(ws.End > po.End, "含 Setup 的完成点必须晚于只含加工的完成点");
        // 首窗 300 分钟（08:00→13:00），余 220 落到次窗 14:00 起 ⇒ 17:40
        Assert.Equal(At(840 + 220), ws.End);
        Assert.Equal(At(840 + 100), po.End);   // 400：余 100 ⇒ 15:40
    }

    /// <summary>
    /// **窗间空档不算有效分钟**：墙钟跨度必须**大于**有效加工，差额正是非工作空档
    /// （1号位 2026-10-25 跨窗裁决口径：Start/End 是墙钟，Duration 是有效加工，二者不相等）。
    /// </summary>
    [Fact]
    public void 窗间空档不算有效分钟_墙钟跨度大于有效加工()
    {
        var slot = CrossWindowSlotLocator.Locate(
            TwoShortWindows(), At(480), TimeSpan.FromMinutes(90), null);

        Assert.NotNull(slot);
        var s = slot!.Value;
        var wall = (s.End - s.Start).TotalMinutes;
        Assert.Equal(150d, wall);          // 08:00→09:00 (60) + 空档 60 + 10:00→10:30 (30)
        Assert.True(wall > 90d);
        Assert.Equal(60d, wall - 90d);     // 差额恰为窗间空档
    }

    // ══════════════════════════════════════════════════════════
    // ② 不改调用方输入（不调整真实批 Min、日历）
    // ══════════════════════════════════════════════════════════

    /// <summary>**不改调用方日历列表**：顺序与内容逐位不变（既有 F5 只钉了占用列表）。</summary>
    [Fact]
    public void 不改调用方日历列表_顺序与内容逐位不变()
    {
        var calendar = TwoLongWindows();
        var before = calendar.Select(w => (w.Start, w.End)).ToList();

        CrossWindowSlotLocator.Locate(calendar, At(480), TimeSpan.FromMinutes(520), null);

        Assert.Equal(before, calendar.Select(w => (w.Start, w.End)).ToList());
        Assert.Equal(2, calendar.Count);
    }

    /// <summary>**乱序占用也不改调用方列表**（内部排副本），且结果与有序输入一致。</summary>
    [Fact]
    public void 乱序占用不改调用方列表_结果与有序一致()
    {
        // 两块占用都放**首窗**：碰到占用块会重置已攒进度（2026-10-29 防重叠修复，既有 F6 钉），
        // 若两窗各放一块会两次重置 ⇒ 剩余量不够，属正确行为而非缺陷。
        var ascending = new List<TimeWindow> { W(480, 500), W(520, 540) };
        var descending = new List<TimeWindow> { W(520, 540), W(480, 500) };
        var snapshot = descending.Select(w => (w.Start, w.End)).ToList();

        var a = CrossWindowSlotLocator.Locate(TwoLongWindows(), At(480), TimeSpan.FromMinutes(400), ascending);
        var b = CrossWindowSlotLocator.Locate(TwoLongWindows(), At(480), TimeSpan.FromMinutes(400), descending);

        Assert.Equal(snapshot, descending.Select(w => (w.Start, w.End)).ToList());
        Assert.NotNull(a);
        Assert.NotNull(b);
        var av = a!.Value;
        var bv = b!.Value;
        Assert.Equal(av.Start, bv.Start);
        Assert.Equal(av.End, bv.End);
    }

    // ══════════════════════════════════════════════════════════
    // ③ 闸门与排不下的如实出口（设计边界，钉住现状）
    // ══════════════════════════════════════════════════════════

    /// <summary>
    /// **闸门边界**：时长比最长窗**多 1 分钟** ⇒ 跨窗成立；
    /// 恰好等于最长窗 ⇒ 交回单窗路径（null）。两侧一起钉，防闸门被偷偷放宽或收紧。
    /// </summary>
    [Fact]
    public void 闸门边界_多一分钟才跨窗_等于最长窗交回单窗()
    {
        var equal = CrossWindowSlotLocator.Locate(TwoLongWindows(), At(480), TimeSpan.FromMinutes(300), null);
        var over = CrossWindowSlotLocator.Locate(TwoLongWindows(), At(480), TimeSpan.FromMinutes(301), null);

        Assert.Null(equal);
        Assert.NotNull(over);
    }

    /// <summary>
    /// **设计边界①（成因②，待 0 明确）**：窗**够长**但被占用挤满 ⇒ 内层闸门不成立 ⇒
    /// 拿不到跨窗兜底，仍如实排不下（返回 null）。
    /// 本轮**钉住现状**，不擅自放宽闸门（属核心算法变更，须 0 批准）。
    /// </summary>
    [Fact]
    public void 设计边界_窗够长但被占满_闸门不成立仍如实排不下()
    {
        // 单窗 600 分钟，时长 500 < 600 ⇒ 闸门不成立；该窗被占满 ⇒ 单窗路径也排不下
        var calendar = new List<TimeWindow> { W(480, 1080) };
        var occupied = new List<TimeWindow> { W(480, 1080) };

        var slot = CrossWindowSlotLocator.Locate(calendar, At(480), TimeSpan.FromMinutes(500), occupied);

        Assert.Null(slot);   // ← 现状：成因②拿不到跨窗兜底（待 0 裁是否放宽）
    }

    /// <summary>占用把跨窗可用量吃到不够 ⇒ 如实 null，**不编造超日期的完成点**。</summary>
    [Fact]
    public void 占用吃掉可用量_累计不够_如实null不编造()
    {
        var calendar = TwoLongWindows();
        var occupied = new List<TimeWindow> { W(480, 780), W(840, 1100) };   // 只剩 40 分钟

        var slot = CrossWindowSlotLocator.Locate(calendar, At(480), TimeSpan.FromMinutes(520), occupied);

        Assert.Null(slot);
    }

    /// <summary>空日历 / 非正时长 ⇒ null（不得抛、不得造窗）。</summary>
    [Fact]
    public void 空日历与非正时长_如实null()
    {
        Assert.Null(CrossWindowSlotLocator.Locate(new List<TimeWindow>(), At(480), TimeSpan.FromMinutes(520), null));
        Assert.Null(CrossWindowSlotLocator.Locate(TwoLongWindows(), At(480), TimeSpan.Zero, null));
        Assert.Null(CrossWindowSlotLocator.Locate(TwoLongWindows(), At(480), TimeSpan.FromMinutes(-5), null));
    }

    /// <summary>**同一资源**：跨窗只在该资源自己的日历上累计，完成点不得超出该资源日历末端。</summary>
    [Fact]
    public void 同一资源累计_完成点不得超出该资源日历末端()
    {
        var calendar = TwoLongWindows();
        var slot = CrossWindowSlotLocator.Locate(calendar, At(480), TimeSpan.FromMinutes(520), null);

        Assert.NotNull(slot);
        var sv = slot!.Value;
        Assert.True(sv.End <= calendar.Max(w => w.End),
            "完成点不得超出该资源日历末端（不得借别的资源/别的窗）");
        Assert.True(sv.Start >= calendar.Min(w => w.Start));
    }

    // ══════════════════════════════════════════════════════════
    // ④ 设计边界②：倒排不跨窗（2026-10-29 定稿）
    // ══════════════════════════════════════════════════════════

    /// <summary>
    /// **设计边界②（待 0 明确）**：倒排在「单窗不足但累计够」时返回
    /// `CrossWindowSemanticsUnverified` ＋ Slot=null，**不静默跨窗**。
    /// 依据 `K07SlotAdapter.cs:56-58`（P2 正排/倒排 AllowCrossWindow 恒 false，跨窗只在 P4 一次性重试开）、
    /// `CrossWindowSlotLocator.cs:186-191` 与 `PhaseTwoInitialScheduler.cs:7498-7501`
    /// （倒排侧无「最后兜底」落点，未排需求一律由 P4 **正排**修复；挂跨窗会是永不生效的死分支）。
    /// 本轮钉住现状，不擅自给倒排加跨窗。
    /// </summary>
    [Fact]
    public void 设计边界_倒排不静默跨窗_显式报语义未验证()
    {
        var outcome = K07SlotAdapter.LocateBackward(
            latestEnd: At(1140),
            duration: TimeSpan.FromMinutes(520),      // > 任一单窗 300，但两窗累计 600 够
            earliestAllowed: At(480),
            resourceId: 1,
            calendar: TwoLongWindows(),
            occupancy: null);

        Assert.Null(outcome.Slot);
        Assert.Equal(SlotOutcome.CrossWindowSemanticsUnverified, outcome.Outcome);
    }

    /// <summary>倒排输入非法（时长 ≤ 0 / 上下界倒置）⇒ 明确区分「输入非法」与「排不下」。</summary>
    [Fact]
    public void 倒排输入非法_与排不下区分()
    {
        var zero = K07SlotAdapter.LocateBackward(
            At(1140), TimeSpan.Zero, At(480), 1, TwoLongWindows(), null);
        var inverted = K07SlotAdapter.LocateBackward(
            At(480), TimeSpan.FromMinutes(60), At(1140), 1, TwoLongWindows(), null);

        Assert.Null(zero.Slot);
        Assert.Null(inverted.Slot);
        Assert.Contains("输入非法", zero.Evidence);
        Assert.Contains("输入非法", inverted.Evidence);
    }
}
