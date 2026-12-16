using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **2026-12-16 LT-CAL 固定矩阵（1号位 消费侧，自建、不改他人测试）——直接驱动生产函数。**
///
/// <para>v1.9 §3 LT-CAL / §5.1：「2/1 只增加一个 LT-CAL 固定矩阵，**复用现有测试**；已正确不改」。
/// 既有 33 个相关测试类（ResourceCalendarResolverTests 76 例、DepartmentWorkWindowProjectorTests、
/// CrossFactoryWorkWindowTests、StageTimingNodeBuilderTests 等）与 2号位 r15082 的
/// CalSprintFixedCaseTests 已钉死**合成/投影侧**三级继承、OFF 不复活、软边界 +180。
/// 本类只补**1号位消费侧**（`StageTimingNodeBuilder` 正/反向工作小时推进）点名而未被显式覆盖的缺口。</para>
///
/// <para>**分工边界（本类重点钉死）**：继承发生在 2号位合成侧；
/// 1号位**只按 (厂, 部门) 精确取窗、不重新继承、不回落需求厂、不造窗**。</para>
///
/// <para>纯内存夹具，不连库、不跑批、不落盘。</para>
/// </summary>
public sealed class K06LtCalWorkHourTests
{
    private static readonly DateTime Mon = new(2027, 1, 11, 0, 0, 0);   // 周一
    private static readonly DateTime Tue = new(2027, 1, 12, 0, 0, 0);   // 周二
    private static readonly DateTime Sat = new(2027, 1, 9, 0, 0, 0);    // 周六
    private const int StageFactory = 3;      // BJ（Stage 实际执行厂）
    private const int DemandFactory = 2;     // CN（需求厂，**故意不同**）
    private const int Dept = 893;
    private const int Mat = 753972;
    private const string Key = "D1";
    private const string Stage = "BJ_SURF";

    private static LogicalProductionDemand Demand()
        => new() { LogicalDemandKey = Key, MaterialId = Mat, FactoryId = DemandFactory, NetOutputQty = 10m };

    private static DepartmentWorkWindow W(int factory, int? dept, DateTime day, int fromHour, int toHour)
        => new() { FactoryId = factory, DepartmentId = dept, Start = day.AddHours(fromHour), End = day.AddHours(toHour) };

    /// <summary>权威 Stage 链给的执行厂（消费侧唯一采信的取厂来源）。</summary>
    private static Dictionary<string, Dictionary<string, int>> ChainFactory(int factory = StageFactory)
        => new(StringComparer.Ordinal) { [Key] = new Dictionary<string, int>(StringComparer.Ordinal) { [Stage] = factory } };

    private static DomainSolveRequest Req(
        List<DepartmentWorkWindow>? windows = null, bool withDeptContext = true, DateTime? planningEnd = null)
        => new()
        {
            PlanningStart = Mon,
            PlanningEnd = planningEnd ?? Mon.AddDays(30),
            DepartmentWorkWindows = windows ?? new List<DepartmentWorkWindow>(),
            MaterialStageDepartmentContexts = withDeptContext
                ? new List<MaterialStageDepartmentContextDto>
                {
                    new() { MaterialId = Mat, StageCode = Stage, ProductionDepartmentId = Dept }
                }
                : new List<MaterialStageDepartmentContextDto>()
        };

    /// <summary>连续两个 08–17 WORK 日（9h/日）。</summary>
    private static List<DepartmentWorkWindow> TwoWorkDays(int? dept = Dept, int factory = StageFactory)
        => new() { W(factory, dept, Mon, 8, 17), W(factory, dept, Tue, 8, 17) };

    private static (bool Ok, DateTime End, string Reason, int Factory, string Level, int? Dept, List<StageCalendarSegment> Consumed)
        Advance(DomainSolveRequest req, DateTime cursor, decimal hours, bool ltOnly = false,
                Dictionary<string, Dictionary<string, int>>? chain = null)
    {
        var consumed = new List<StageCalendarSegment>();
        var ok = StageTimingNodeBuilder.TryAdvanceByWorkHoursWithFactory(
            req, Demand(), Stage, cursor, hours,
            out var end, out var reason, out var factory,
            consumed, out var level, out var usedDept,
            ltOnly, chain ?? ChainFactory(), null);
        return (ok, end, reason, factory, level, usedDept, consumed);
    }

    // ══════════════════════════════════════════════════════════
    // ① 工作小时累计 —— **不得把 WORK 改 ELAPSED**
    // ══════════════════════════════════════════════════════════

    /// <summary>
    /// **LT-CAL 点名核心例**：12h，连续两个 08–17 WORK 日 ⇒ **第二天 11:00**。
    /// 若按自然时间（ELAPSED）算会得到当日 20:00 —— 本例同时反证这一点。
    /// </summary>
    [Fact]
    public void 十二小时跨两个WORK日_次日十一点_而非当日二十点()
    {
        var r = Advance(Req(TwoWorkDays()), Mon.AddHours(8), 12m);

        Assert.True(r.Ok, r.Reason);
        Assert.Equal(Tue.AddHours(11), r.End);
        Assert.NotEqual(Mon.AddHours(20), r.End);   // ← ELAPSED 的错误答案
    }

    /// <summary>同日窗口足够 ⇒ 按真实小时推进（不多扣 OFF）。</summary>
    [Fact]
    public void 同日窗口足够_按真实小时推进()
    {
        var r = Advance(Req(TwoWorkDays()), Mon.AddHours(8), 3m);

        Assert.True(r.Ok);
        Assert.Equal(Mon.AddHours(11), r.End);
    }

    /// <summary>**起始当天合法余时可计入**：15:00 起推 5h ⇒ 当日余 2h ＋ 次日 3h = 次日 11:00。</summary>
    [Fact]
    public void 起始当天合法余时计入_跨日补足()
    {
        var r = Advance(Req(TwoWorkDays()), Mon.AddHours(15), 5m);

        Assert.True(r.Ok);
        Assert.Equal(Tue.AddHours(11), r.End);
    }

    /// <summary>**周末 OFF**：游标在周六 ⇒ 推进到周一 WORK 窗，OFF 时段自然不计。</summary>
    [Fact]
    public void 周末OFF_游标在周六_推进到周一WORK窗()
    {
        var r = Advance(Req(TwoWorkDays()), Sat.AddHours(10), 3m);

        Assert.True(r.Ok);
        Assert.Equal(Mon.AddHours(11), r.End);
    }

    /// <summary>**窗口用尽仍不足** ⇒ INSUFFICIENT_WORK，**不回落 8h/7×24**、不伪造确定完工。</summary>
    [Fact]
    public void 窗口用尽仍不足_INSUFFICIENT_WORK_不回落八小时或七乘二十四()
    {
        var r = Advance(Req(new List<DepartmentWorkWindow> { W(StageFactory, Dept, Mon, 8, 17) }), Mon.AddHours(8), 20m);

        Assert.False(r.Ok);
        Assert.Equal(UntimedStageReasons.InsufficientWork, r.Reason);
    }

    /// <summary>**证据逐片**：consumed 记的是**实际消耗区间**，不是窗口全长。</summary>
    [Fact]
    public void 日历证据逐片记录实际消耗而非窗口全长()
    {
        var r = Advance(Req(TwoWorkDays()), Mon.AddHours(8), 12m);

        Assert.True(r.Ok);
        Assert.Equal(2, r.Consumed.Count);
        Assert.Equal(9m, r.Consumed[0].Hours);          // 周一整窗 9h
        Assert.Equal(Mon.AddHours(17), r.Consumed[0].End);
        Assert.Equal(3m, r.Consumed[1].Hours);          // 周二只消耗 3h
        Assert.Equal(Tue.AddHours(11), r.Consumed[1].End);
        Assert.Equal(12m, r.Consumed.Sum(x => x.Hours));
    }

    // ══════════════════════════════════════════════════════════
    // ② 0h / 负值 —— 合法命中，不需日历
    // ══════════════════════════════════════════════════════════

    /// <summary>**合法 0h 命中**：无任何 WORK 窗口也成功，时间确定＝游标（0h 不进无窗判定）。</summary>
    [Fact]
    public void 合法零小时_无窗口也命中_不进无窗判定()
    {
        var r = Advance(Req(new List<DepartmentWorkWindow>()), Mon.AddHours(8), 0m);

        Assert.True(r.Ok);
        Assert.Equal(Mon.AddHours(8), r.End);
        Assert.Equal(string.Empty, r.Reason);
    }

    /// <summary>**负值夹到 0**：游标不动，**不得让时钟倒退**（契约：折算为 0 或负按命中产出）。</summary>
    [Fact]
    public void 负值夹到零_游标不动不倒退()
    {
        var r = Advance(Req(new List<DepartmentWorkWindow>()), Mon.AddHours(8), -5m);

        Assert.True(r.Ok);
        Assert.Equal(Mon.AddHours(8), r.End);
    }

    // ══════════════════════════════════════════════════════════
    // ③ LT-only vs 普通 Stage —— 两个载体分开、消费侧不重新继承
    // ══════════════════════════════════════════════════════════

    /// <summary>
    /// **LT-only（FINAL/OUTS）无部门、无资源**：不查 MSDC，按**厂级行**（DepartmentId=null）推进，
    /// 级别 FACTORY_LEVEL、usedDepartmentId=null。
    /// </summary>
    [Fact]
    public void LTonly_无MSDC部门_走厂级行成功()
    {
        var windows = new List<DepartmentWorkWindow> { W(StageFactory, null, Mon, 8, 17), W(StageFactory, null, Tue, 8, 17) };
        var r = Advance(Req(windows, withDeptContext: false), Mon.AddHours(8), 12m, ltOnly: true);

        Assert.True(r.Ok, r.Reason);
        Assert.Equal(Tue.AddHours(11), r.End);
        Assert.Equal(StageCalendarEvidenceLevels.FactoryLevel, r.Level);
        Assert.Null(r.Dept);
        Assert.Equal(StageFactory, r.Factory);
    }

    /// <summary>**LT-only 不得取部门级行**：只有部门行、无厂级行 ⇒ NO_WORK_WINDOW（不混用两套载体）。</summary>
    [Fact]
    public void LTonly_只有部门级行_不得借用()
    {
        var r = Advance(Req(TwoWorkDays()), Mon.AddHours(8), 3m, ltOnly: true);

        Assert.False(r.Ok);
        Assert.Equal(UntimedStageReasons.NoWorkWindow, r.Reason);
    }

    /// <summary>**普通 Stage 缺部门身份** ⇒ MISSING_DEPARTMENT_CONTEXT，**不猜部门**。</summary>
    [Fact]
    public void 普通Stage_缺部门身份_不猜()
    {
        var r = Advance(Req(TwoWorkDays(), withDeptContext: false), Mon.AddHours(8), 3m);

        Assert.False(r.Ok);
        Assert.Equal(UntimedStageReasons.MissingDepartmentContext, r.Reason);
    }

    /// <summary>
    /// **分工边界（重点）**：普通 Stage 有部门身份但**本级无窗**（只有厂级行）⇒ NO_WORK_WINDOW。
    /// 继承是 2号位合成侧的职责（合成后部门行就已存在）；**1号位消费侧不得自行拿厂级行顶替**。
    /// </summary>
    [Fact]
    public void 普通Stage_本级无窗只有厂级行_消费侧不自行继承()
    {
        var windows = new List<DepartmentWorkWindow> { W(StageFactory, null, Mon, 8, 17) };
        var r = Advance(Req(windows), Mon.AddHours(8), 3m);

        Assert.False(r.Ok);
        Assert.Equal(UntimedStageReasons.NoWorkWindow, r.Reason);
    }

    /// <summary>普通 Stage 部门级行存在 ⇒ 成功，级别 DEPARTMENT_LEVEL、部门与厂同源记录。</summary>
    [Fact]
    public void 普通Stage_部门级行存在_成功且DEPARTMENT_LEVEL()
    {
        var r = Advance(Req(TwoWorkDays()), Mon.AddHours(8), 3m);

        Assert.True(r.Ok);
        Assert.Equal(StageCalendarEvidenceLevels.DepartmentLevel, r.Level);
        Assert.Equal(Dept, r.Dept);
        Assert.Equal(StageFactory, r.Factory);
    }

    /// <summary>**真实缺窗**（该厂该部门一行都没有）⇒ NO_WORK_WINDOW，不造窗、不补 8h。</summary>
    [Fact]
    public void 真实缺窗_NO_WORK_WINDOW_不造窗()
    {
        var r = Advance(Req(new List<DepartmentWorkWindow>()), Mon.AddHours(8), 3m);

        Assert.False(r.Ok);
        Assert.Equal(UntimedStageReasons.NoWorkWindow, r.Reason);
    }

    // ══════════════════════════════════════════════════════════
    // ④ 实际执行厂 —— 不得借错厂、不得回落需求厂
    // ══════════════════════════════════════════════════════════

    /// <summary>
    /// **实际 Stage 厂 ≠ Demand 厂**：链给 BJ(3)，需求厂是 CN(2)。
    /// 必须用 BJ 的窗；CN 侧放一个**诱饵窗**，若借错厂会算出不同答案。
    /// </summary>
    [Fact]
    public void 实际Stage厂不同Demand厂_用链给的厂不借错厂()
    {
        var windows = TwoWorkDays();                                   // BJ(3) 08–17
        windows.Add(W(DemandFactory, Dept, Mon, 0, 24));               // CN(2) 诱饵：全天窗
        var r = Advance(Req(windows), Mon.AddHours(8), 12m);

        Assert.True(r.Ok);
        Assert.Equal(StageFactory, r.Factory);
        Assert.Equal(Tue.AddHours(11), r.End);                         // 借错厂会得到 Mon 20:00
        Assert.NotEqual(Mon.AddHours(20), r.End);
    }

    /// <summary>**链未给该 Stage 的执行厂** ⇒ StageFactoryUnknown，**不回落需求厂**（v2.11 §2 / FRZ-04）。</summary>
    [Fact]
    public void 链未给Stage执行厂_不回落需求厂()
    {
        var windows = TwoWorkDays(Dept, DemandFactory);                // 只有需求厂的窗
        var r = Advance(Req(windows), Mon.AddHours(8), 3m,
            chain: new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal));

        Assert.False(r.Ok);
        Assert.Equal(UntimedStageReasons.StageFactoryUnknown, r.Reason);
    }

    // ══════════════════════════════════════════════════════════
    // ⑤ 反向（倒排）—— 与正向同口径
    // ══════════════════════════════════════════════════════════

    /// <summary>
    /// **反向 12h**：从周二 17:00 往回退 ⇒ 周二 08–17 消耗 9h，余 3h 落到周一 17:00−3h = **周一 14:00**。
    /// 与正向「周一 08:00 + 12h = 周二 11:00」互为镜像口径（都按 WORK 小时，不是自然时间）。
    /// </summary>
    [Fact]
    public void 反向十二小时_按WORK小时回退而非自然时间()
    {
        var ok = StageTimingNodeBuilder.TryRetreatByWorkHours(
            Req(TwoWorkDays()), Demand(), Stage, Tue.AddHours(17), 12m,
            out var start, out var reason, false, ChainFactory(), null);

        Assert.True(ok, reason);
        Assert.Equal(Mon.AddHours(14), start);
        Assert.NotEqual(Tue.AddHours(5), start);   // ← 自然时间回退的错误答案
    }

    /// <summary>反向 0h ⇒ 游标不动（合法命中，不查窗）。</summary>
    [Fact]
    public void 反向零小时_游标不动()
    {
        var ok = StageTimingNodeBuilder.TryRetreatByWorkHours(
            Req(new List<DepartmentWorkWindow>()), Demand(), Stage, Tue.AddHours(17), 0m,
            out var start, out _, false, ChainFactory(), null);

        Assert.True(ok);
        Assert.Equal(Tue.AddHours(17), start);
    }

    /// <summary>反向缺部门身份 ⇒ 与正向同口径 MISSING_DEPARTMENT_CONTEXT。</summary>
    [Fact]
    public void 反向缺部门身份_与正向同口径()
    {
        var ok = StageTimingNodeBuilder.TryRetreatByWorkHours(
            Req(TwoWorkDays(), withDeptContext: false), Demand(), Stage, Tue.AddHours(17), 3m,
            out _, out var reason, false, ChainFactory(), null);

        Assert.False(ok);
        Assert.Equal(UntimedStageReasons.MissingDepartmentContext, reason);
    }

    // ══════════════════════════════════════════════════════════
    // ⑥ 软边界 +180 —— 计划期后的窗口仍可用
    // ══════════════════════════════════════════════════════════

    /// <summary>
    /// **软边界 +180**：窗口落在 planningEnd 之后但在 +180 内 ⇒ 仍可推进（不截断）。
    /// 与 2号位 CalSprintFixedCaseTests 的投影侧同常量口径互为两端。
    /// </summary>
    [Fact]
    public void 软边界加180_计划期后窗口仍可用()
    {
        var planningEnd = Mon.AddDays(1);
        var late = planningEnd.AddDays(100);                            // 计划期后 100 天（< +180）
        var windows = new List<DepartmentWorkWindow> { W(StageFactory, Dept, late, 8, 17) };
        var req = Req(windows, planningEnd: planningEnd);

        var r = Advance(req, late.AddHours(8), 3m);

        Assert.True(r.Ok, r.Reason);
        Assert.Equal(late.AddHours(11), r.End);
    }

    /// <summary>**消费侧不自行造窗**：计划期再长，无窗口就是无窗口（造窗/继承属 2号位合成侧）。</summary>
    [Fact]
    public void 无窗口时消费侧不自行造窗即使计划期很长()
    {
        var req = Req(new List<DepartmentWorkWindow>(), planningEnd: Mon.AddDays(365));

        var r = Advance(req, Mon.AddHours(8), 3m);

        Assert.False(r.Ok);
        Assert.Equal(UntimedStageReasons.NoWorkWindow, r.Reason);
    }
}
