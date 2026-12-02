using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **A34 段字段填值**（2号位 r14605 落 Core 载体，1号位 2026-12-02 填值）。
///
/// <para>与 `A34SegmentEvidenceAndParentKeyTests`（2号位 的**投影**测试，手工造 Fact 验 JSON）互补：
/// 本文件验**填值侧**——`StageTimingNodeBuilder.BuildCore` 是否真把值算进 `DemandCompletionFact` / `StageTimingSegmentFact`。</para>
///
/// <para>钉死 6 件事：
/// ① `ApplicableInputQty` 取 `StageProcessQuantities.PlannedProcessQty`（**投入侧**，非净量）；
/// ② `IsTrusted` 新 Run 恒 true/false，**不填 null**；
/// ③ `UntimedStages` 落「没产段」的 Stage 及原因（缺 LT / 无窗）；
/// ④ 前段失败 ⇒ 后段 `IsTrusted=false` 且 `UntrustedReason=CURSOR_BROKEN_BEFORE`；
/// ⑤ `CalendarEvidence` 给**实际消耗片**＋级别/厂/部门；
/// ⑥ `HandoffWait` 命中才给（未命中 null，不填 0）。
/// 纯内存，直调 `BuildCore`，不连库。</para>
/// </summary>
public class A34SegmentFieldFillTests
{
    private static readonly DateTime Start = new DateTime(2026, 9, 1);
    private static readonly DateTime TerminalEnd = Start.AddDays(2).AddHours(9);
    private const int Mat = 1001;
    private const int Dept = 100;
    private const string Dem = "D1";

    [Fact]
    public void 段字段全填_适用量取投入侧_日历证据给实耗片_LT来源透传()
    {
        var request = BuildRequest(
            leadTimes: new[] { Fact("CN_FINAL", 4m, sourceRowId: 555L) },
            workWindows: true,
            processQties: new[]
            {
                new DemandStageProcessQuantity
                {
                    LogicalDemandKey = Dem,
                    StageCode = "CN_FINAL",
                    PlannedProcessQty = 37.3737m
                }
            });

        var fact = Assert.Single(StageTimingNodeBuilder.BuildCore(request, Stages(), Terminals()));

        var seg = Assert.Single(fact.StageTimings);
        Assert.Equal("CN_FINAL", seg.StageCode);
        // ① 投入侧量（不是净量 37）
        Assert.Equal(37.3737m, seg.ApplicableInputQty);
        // ② 恒 true，不填 null
        Assert.True(seg.IsTrusted);
        Assert.Null(seg.UntrustedReason);
        // ⑤ 日历证据：部门级 + 实耗片
        Assert.NotNull(seg.CalendarEvidence);
        Assert.Equal("DEPARTMENT_LEVEL", seg.CalendarEvidence!.Level);
        Assert.Equal(1, seg.CalendarEvidence.FactoryId);
        Assert.Equal(Dept, seg.CalendarEvidence.DepartmentId);
        Assert.NotEmpty(seg.CalendarEvidence.Segments);
        Assert.All(seg.CalendarEvidence.Segments, s => Assert.True(s.Hours > 0m));
        // ④ LT 来源透传
        Assert.Equal(555L, seg.SourceLeadTimeRowId);
        // ⑥ 未命中交接 ⇒ null（不是 0）
        Assert.Null(seg.HandoffWait);
        // 段可见 ⇒ UntimedStages 为空
        Assert.Empty(fact.UntimedStages);
    }

    [Fact]
    public void 无工作窗_不产段_UntimedStages记NO_WORK_WINDOW()
    {
        var request = BuildRequest(leadTimes: new[] { Fact("CN_FINAL", 4m) }, workWindows: false);
        // 厂由链给出（否则会先落到 STAGE_FACTORY_UNKNOWN），本用例要的是「厂已知但无窗」。
        var factoryIdByStage = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal)
        {
            [Dem] = new Dictionary<string, int>(StringComparer.Ordinal) { ["CN_FINAL"] = 1 }
        };

        var fact = Assert.Single(StageTimingNodeBuilder.BuildCore(
            request, Stages(), Terminals(), stageFactoryIdByDemandStage: factoryIdByStage));

        Assert.Empty(fact.StageTimings);
        var untimed = Assert.Single(fact.UntimedStages);
        Assert.Equal("CN_FINAL", untimed.StageCode);
        Assert.Equal(UntimedStageReasons.NoWorkWindow, untimed.Reason);
    }

    [Fact]
    public void 缺LT_不产段_UntimedStages记STAGE_LEADTIME_MISSING()
    {
        var request = BuildRequest(leadTimes: Array.Empty<StageLeadTimeFact>(), workWindows: true);

        var fact = Assert.Single(StageTimingNodeBuilder.BuildCore(request, Stages(), Terminals()));

        Assert.Empty(fact.StageTimings);
        var untimed = Assert.Single(fact.UntimedStages);
        Assert.Equal(UntimedStageReasons.StageLeadTimeMissing, untimed.Reason);
    }

    [Fact]
    public void 前段失败_后段产段但不可信_原因CURSOR_BROKEN_BEFORE()
    {
        // CN_A 无 LT（失败）→ CN_B 有 LT（产段，但游标建在断链上）
        var request = BuildRequest(
            leadTimes: new[] { Fact("CN_B", 2m) },
            workWindows: true,
            extraChain: new[] { ("CN_A", 3), ("CN_B", 4) });

        var fact = Assert.Single(StageTimingNodeBuilder.BuildCore(
            request, Stages("CN_A", "CN_B"), Terminals()));

        var seg = Assert.Single(fact.StageTimings);
        Assert.Equal("CN_B", seg.StageCode);
        Assert.False(seg.IsTrusted);
        Assert.Equal(StageUntrustedReason.CursorBrokenBefore, seg.UntrustedReason);
        // 失败段出现在 UntimedStages
        Assert.Contains(fact.UntimedStages, u =>
            u.StageCode == "CN_A" && u.Reason == UntimedStageReasons.StageLeadTimeMissing);
    }

    [Fact]
    public void 交接等待命中_段带HandoffWait_含分钟与时基()
    {
        var request = BuildRequest(
            leadTimes: new[] { Fact("CN_FINAL", 4m) },
            workWindows: true,
            handoff: new StageHandoffWaitRule
            {
                FactoryCode = "F1",
                FromStageCode = "CN_MACH",
                ToStageCode = "CN_FINAL",
                WaitMinutes = 240,
                TimeBasis = StageHandoffTimeBasis.ELAPSED,
                IsActive = true
            });
        // 交接键 = 目标 Stage 的执行厂（按 (demand, stage) → FactoryCode）
        var factoryByDemandStage = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal)
        {
            [Dem] = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["CN_FINAL"] = "F1",
                ["CN_MACH"] = "F1"
            }
        };

        var fact = Assert.Single(StageTimingNodeBuilder.BuildCore(
            request, Stages(), Terminals(), stageFactoryByDemandStage: factoryByDemandStage));

        var seg = Assert.Single(fact.StageTimings);
        Assert.NotNull(seg.HandoffWait);
        Assert.Equal(240, seg.HandoffWait!.WaitMinutes);
        Assert.Equal("ELAPSED", seg.HandoffWait.TimeBasis);
        Assert.Equal("CN_MACH", seg.HandoffWait.FromStageCode);
        Assert.Equal("CN_FINAL", seg.HandoffWait.ToStageCode);
    }

    // ─────────────────────── 夹具 ───────────────────────

    private static StageLeadTimeFact Fact(string stage, decimal hours, long? sourceRowId = null)
        => new()
        {
            MaterialId = Mat,
            StageCode = stage,
            LeadTimeHours = hours,
            MatchLevel = "DEPT_EXACT",
            SourceRowId = sourceRowId
        };

    private static IReadOnlyDictionary<int, HashSet<string>> Stages(params string[] extra)
    {
        var set = new HashSet<string>(StringComparer.Ordinal) { "CN_FINAL" };
        foreach (var s in extra) set.Add(s);
        return new Dictionary<int, HashSet<string>> { [Mat] = set };
    }

    private static IReadOnlyDictionary<string, FinalTaskDraft> Terminals()
        => new Dictionary<string, FinalTaskDraft>(StringComparer.Ordinal)
        {
            [Dem] = new FinalTaskDraft
            {
                FinalDraftId = "F1",
                SourceDraftId = Dem,
                MaterialId = Mat,
                StageCode = "CN_MACH",
                OperationCode = "M01",
                PlannedStartTime = TerminalEnd.AddHours(-1),
                PlannedEndTime = TerminalEnd
            }
        };

    private static DomainSolveRequest BuildRequest(
        IReadOnlyList<StageLeadTimeFact> leadTimes,
        bool workWindows,
        IReadOnlyList<DemandStageProcessQuantity>? processQties = null,
        IReadOnlyList<(string Stage, int Seq)>? extraChain = null,
        StageHandoffWaitRule? handoff = null)
    {
        var stages = new List<StageSequenceStep>
        {
            new() { StageCode = "CN_MACH", StageSeq = 2, ProductionDepartmentId = Dept, StageFactoryId = 1 }
        };
        if (extraChain is not null)
        {
            foreach (var ex in extraChain)
            {
                stages.Add(new StageSequenceStep
                {
                    StageCode = ex.Stage,
                    StageSeq = ex.Seq,
                    ProductionDepartmentId = Dept,
                    StageFactoryId = 1
                });
            }
        }
        stages.Add(new StageSequenceStep
        {
            StageCode = "CN_FINAL",
            StageSeq = 10,
            ProductionDepartmentId = Dept,
            StageFactoryId = 1
        });

        var windows = new List<DepartmentWorkWindow>();
        if (workWindows)
        {
            for (var d = 0; d < 10; d++)
            {
                var day = Start.AddDays(d);
                windows.Add(new DepartmentWorkWindow
                {
                    FactoryId = 1,
                    DepartmentId = Dept,
                    Start = day.AddHours(8),
                    End = day.AddHours(17)
                });
            }
        }

        return new DomainSolveRequest
        {
            PlanVersionId = 1,
            DomainKey = "DOM",
            PlanningStart = Start,
            PlanningEnd = Start.AddDays(30),
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new()
                {
                    LogicalDemandKey = Dem,
                    PlanVersionId = 1L,
                    DomainKey = "DOM",
                    AllocationSequence = 1,
                    DemandKey = Dem,
                    MaterialId = Mat,
                    FactoryId = 1,
                    StartStageCode = "CN_MACH",
                    NetOutputQty = 37m,
                    PlannedProcessQty = 37.3737m,
                    RequiredAvailableTime = Start.AddDays(20),
                    DemandSequence = 1
                }
            },
            StageSequenceChains = new List<StageSequenceChain>
            {
                new() { MaterialId = Mat, Stages = stages }
            },
            StageLeadTimes = leadTimes,
            MaterialStageDepartmentContexts = stages.Select(s => new MaterialStageDepartmentContextDto
            {
                MaterialId = Mat,
                StageCode = s.StageCode,
                ProductionDepartmentId = Dept
            }).ToList(),
            DepartmentWorkWindows = windows,
            StageProcessQuantities = processQties ?? Array.Empty<DemandStageProcessQuantity>(),
            StrategySnapshot = new SolverStrategySnapshot
            {
                StageHandoffWaitRules = handoff is null
                    ? Array.Empty<StageHandoffWaitRule>()
                    : new[] { handoff }
            }
        };
    }
}
