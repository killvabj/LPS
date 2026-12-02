using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using LPS.APS.Application.Services;
using LPS.APS.Core.Dto;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// 2026-12-02 与 1号位 对齐的两处：
/// ① A34 段新增证据字段（适用量／可信／日历／LT 行／交接等待）与「没产段」清单；
/// ② 绑定补 `ParentDemandKey` 的**唯一父**判据（多父/无生产方一律留空）。
/// </summary>
public class A34SegmentEvidenceAndParentKeyTests
{
    private const int Pv = 999692;
    private const int Run = 999539;
    private const string Domain = "FAMILY_CYL";
    private static readonly DateTime T0 = new(2026, 12, 1, 8, 0, 0);

    private static LogicalProductionDemand Demand(string key)
        => new()
        {
            LogicalDemandKey = key,
            PlanVersionId = Pv,
            DomainKey = Domain,
            DemandKey = "ORDER_7_M_1",
            OrderId = 7,
            MaterialId = 5001,
            FactoryId = 6,
            NetOutputQty = 10m,
            StartStageCode = "CN_MACH"
        };

    private static DemandCompletionFact Fact(string key, StageTimingSegmentFact? segment = null,
        IReadOnlyList<UntimedStageFact>? untimed = null)
        => new()
        {
            LogicalDemandKey = key,
            MaterialId = 5001,
            CompletionTime = T0,
            AvailableTime = T0,
            CompletionTimeCertain = true,
            StageTimings = segment is null ? Array.Empty<StageTimingSegmentFact>() : new[] { segment },
            UntimedStages = untimed ?? Array.Empty<UntimedStageFact>()
        };

    private static StageTimingSegmentFact Segment() => new()
    {
        StageCode = "CN_MACH",
        StartTime = T0,
        EndTime = T0.AddHours(2),
        LeadTimeHours = 2m,
        MatchLevel = "DEPT_EXACT",
        ApplicableInputQty = 12.5m,
        IsTrusted = false,
        UntrustedReason = StageUntrustedReason.CursorBrokenBefore,
        SourceLeadTimeRowId = 98765,
        CalendarEvidence = new StageCalendarEvidence
        {
            Level = "DEPARTMENT_LEVEL",
            FactoryId = 6,
            DepartmentId = 991,
            Segments = new[]
            {
                new StageCalendarSegment { Start = T0, End = T0.AddHours(1), Hours = 1m },
                new StageCalendarSegment { Start = T0.AddHours(1), End = T0.AddHours(2), Hours = 1m }
            }
        },
        HandoffWait = new StageHandoffWaitEvidence
        {
            FactoryCode = "CN",
            FromStageCode = "CN_SURF",
            ToStageCode = "CN_MACH",
            WaitMinutes = 240,
            TimeBasis = "WORK"
        }
    };

    // ── ① 段字段原样落 JSON（G4 字段名）─────────────────────────────────────
    [Fact]
    public void 段证据字段_按G4字段名落StageSegmentsJson()
    {
        var r = DemandStageTimingProjector.Project(
            Pv, Run, Domain, new[] { Demand("K1") }, new[] { Fact("K1", Segment()) });

        var json = r.Rows.Single().StageSegmentsJson;
        json.Should().Contain("\"ApplicableInputQty\":12.5");
        json.Should().Contain("\"IsTrusted\":false");
        json.Should().Contain("CURSOR_BROKEN_BEFORE");
        json.Should().Contain("\"SourceLeadTimeRef\":98765", "G4 07 的字段名就是 SourceLeadTimeRef");
        json.Should().Contain("\"CalendarEvidenceRef\"");
        json.Should().Contain("\"DepartmentId\":991");
        json.Should().Contain("\"WaitMinutes\":240");
        json.Should().Contain("\"TimeBasis\":\"WORK\"");
    }

    [Fact]
    public void 未命中与不可用项_落null不填零()
    {
        var seg = new StageTimingSegmentFact
        {
            StageCode = "CN_MACH", StartTime = T0, EndTime = T0.AddHours(1),
            LeadTimeHours = 1m, MatchLevel = "GLOBAL_STAGE_DEFAULT"
        };

        var r = DemandStageTimingProjector.Project(
            Pv, Run, Domain, new[] { Demand("K1") }, new[] { Fact("K1", seg) });

        var json = r.Rows.Single().StageSegmentsJson;
        json.Should().Contain("\"ApplicableInputQty\":null");
        json.Should().Contain("\"HandoffWait\":null", "未命中不得填 0 分钟");
        json.Should().Contain("\"SourceLeadTimeRef\":null");
    }

    // ── ② 「没产段」的 Stage 落证据，不混进段数组 ─────────────────────────────
    [Fact]
    public void 未产段的Stage_只进UntimedStages不进段数组()
    {
        var r = DemandStageTimingProjector.Project(
            Pv, Run, Domain, new[] { Demand("K1") },
            new[] { Fact("K1", Segment(), new[]
            {
                new UntimedStageFact { StageCode = "CN_SURF", Reason = UntimedStageReasons.NoWorkWindow },
                new UntimedStageFact { StageCode = "CN_OUTS", Reason = UntimedStageReasons.StageLeadTimeMissing }
            }) });

        var row = r.Rows.Single();
        row.StageSegmentsJson.Should().Contain("CN_MACH");
        // 只断言「没有以 StageCode 身份出现」：CN_SURF 仍可能作为交接等待的 FromStageCode 出现在证据里。
        row.StageSegmentsJson.Should().NotContain("\"StageCode\":\"CN_SURF\"",
            "失败段不得混进有时间的段数组");
        row.EvidenceJson.Should().Contain("UntimedStages");
        row.EvidenceJson.Should().Contain("NO_WORK_WINDOW");
        row.EvidenceJson.Should().Contain("STAGE_LEADTIME_MISSING");
    }

    // ── ③ 父需求键：唯一父才填 ───────────────────────────────────────────────
    private static MaterialRequirementLink Link(string producer, string? consumer)
        => new() { ProducerLogicalDemandKey = producer, ConsumerLogicalDemandKey = consumer ?? string.Empty };

    [Fact]
    public void 唯一父_映射到父键()
    {
        var map = PeggingOrchestrator.BuildParentDemandKeyMap(new[]
        {
            Link("CHILD", "PARENT")
        });

        map["CHILD"].Should().Be("PARENT");
    }

    [Fact]
    public void 多父_值为null而不是首条()
    {
        var map = PeggingOrchestrator.BuildParentDemandKeyMap(new[]
        {
            Link("CHILD", "P_A"),
            Link("CHILD", "P_B")
        });

        map.Should().ContainKey("CHILD");
        map["CHILD"].Should().BeNull("多父歧义必须留空，绝不能取首条");
    }

    [Fact]
    public void 无生产方链接_CaseB_不进字典()
    {
        var map = PeggingOrchestrator.BuildParentDemandKeyMap(new[]
        {
            new MaterialRequirementLink { ConsumerLogicalDemandKey = "P_A", ProducerLogicalDemandKey = null }
        });

        map.Should().BeEmpty("全库存/采购占位的子件没有生产方需求，不得凭空造键");
    }
}
