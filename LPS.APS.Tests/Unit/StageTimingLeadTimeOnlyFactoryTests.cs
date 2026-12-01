using System;
using System.Collections.Generic;
using LPS.APS.Core.Dto;
using LPS.APS.Core.Entities.APS;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **0号位 2026-11-29 r14511 审核 §二 / FRZ-04**：
/// 无 Routing（LT-only）Stage 的日历必须取**当前 Stage 的权威执行厂**——
/// 链给的 <c>StageFactoryId</c> → 当前 Stage 部门唯一所属厂 → 未知即失败；
/// **不得**继承上一 Stage 的厂（r14506 的继承逻辑已撤回）。
/// </summary>
public class StageTimingLeadTimeOnlyFactoryTests
{
    private static readonly DateTime T0 = new(2026, 11, 21, 8, 0, 0);

    private static DomainSolveRequest BuildRequest()
        => new()
        {
            PlanVersionId = 1,
            DomainKey = "D",
            PlanningStart = T0,
            PlanningEnd = T0.AddDays(30),
            LogicalProductionDemands = new List<LogicalProductionDemand>(),
            DepartmentWorkWindows = new[]
            {
                // 厂 7（前 Stage 的厂）：给一个很宽的窗，若被错误继承会得到更早的完成
                new DepartmentWorkWindow { FactoryId = 7, DepartmentId = null, Start = T0, End = T0.AddHours(24) },
                // 厂 9（当前 LT-only Stage 的厂）：只有 2 小时
                new DepartmentWorkWindow { FactoryId = 9, DepartmentId = null, Start = T0.AddHours(8), End = T0.AddHours(10) }
            }
        };

    private static LogicalProductionDemand BuildDemand()
        => new()
        {
            LogicalDemandKey = "D-FINAL",
            PlanVersionId = 1L,
            DomainKey = "D",
            DemandKey = "D-FINAL",
            DemandSequence = 1,
            AllocationSequence = 1,
            MaterialId = 990001,
            FactoryId = 1,
            FactoryCode = "F1",
            StartStageCode = "FINAL",
            NetOutputQty = 1,
            PlannedProcessQty = 1,
            UOM = "PS"
        };

    [Fact]
    public void LT_only段_使用当前Stage的链给定厂_而不是上一段厂()
    {
        var map = new Dictionary<string, Dictionary<string, int>>
        {
            ["D-FINAL"] = new() { ["FINAL"] = 9 }
        };
        var ok = StageTimingNodeBuilder.TryAdvanceByWorkHoursWithFactory(
            BuildRequest(), BuildDemand(), "FINAL", T0.AddHours(8), hours: 2m,
            out var end, out var reason, out var usedFactory,
            isLeadTimeOnly: true, stageFactoryIdByDemandStage: map);

        Assert.True(ok, reason);
        Assert.Equal(9, usedFactory);
        Assert.Equal(T0.AddHours(10), end);   // 只能落在厂 9 的 2 小时窗里
    }

    [Fact]
    public void LT_only段_无当前Stage厂也无部门时失败_不回落上一段厂()
    {
        var ok = StageTimingNodeBuilder.TryAdvanceByWorkHoursWithFactory(
            BuildRequest(), BuildDemand(), "FINAL", T0.AddHours(8), hours: 2m,
            out _, out var reason, out _,
            isLeadTimeOnly: true);

        Assert.False(ok);
        Assert.Equal("STAGE_FACTORY_UNKNOWN", reason);
    }
}
