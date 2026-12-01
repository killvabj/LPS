using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// 2026-11-30：Phase5 入口**跨物料时序最终一致性校正**（`RepairCrossMaterialInversions`）回归测试。
///
/// 缺陷背景（PV999682/CYL，r14541 实测）：Phase2 记 `demandCompletion[子件]=12-01`、父件据此排 12-01；
/// 之后 Phase4 修他人时把共享 Stage 批挪晚，子件实际完工变 12-04 ⇒ Phase5 报 `DEPORD`、整域 0 任务。
/// 校正后应满足 `父开工 >= 子完工 + lag`，且不与第三方 Task 抢资源。
///
/// 纯内存，不连库、不重放、不写文件。
/// </summary>
public class CrossMaterialInversionRepairTests
{
    private static FinalTaskDraft Task(
        string id, string demand, int materialId, int resourceId,
        DateTime start, DateTime end, string op = "M101", string stage = "CN_ASSY")
        => new()
        {
            FinalDraftId = id,
            SourceDraftId = demand,
            MaterialId = materialId,
            FactoryId = 1,
            StageCode = stage,
            OperationCode = op,
            ResourceId = resourceId,
            RouteCode = "R",
            PathId = 1,
            Quantity = 1m,
            PlannedProcessQty = 1m,
            UOM = "PS",
            PlannedStartTime = start,
            PlannedEndTime = end,
            SetupTime = 0m,
            IsCriticalPath = true,                 // 校验克隆不漏字段
            Duration = (decimal)(end - start).TotalMinutes,
            EffectiveProcessMinutes = (decimal)(end - start).TotalMinutes
        };

    private static ConstraintContext Constraints(string parent, string child, decimal lagMinutes = 0m)
    {
        var c = new ConstraintContext();
        c.CrossMaterialParentToChildren[parent] = new List<string> { child };
        if (lagMinutes != 0m)
        {
            c.CrossMaterialLagMinutes[(parent, child)] = lagMinutes;
        }
        return c;
    }

    [Fact]
    public void 父件早于子件完工_后移到子件完工之后()
    {
        var t0 = new DateTime(2026, 12, 1, 11, 37, 0);
        var childEnd = new DateTime(2026, 12, 4, 13, 15, 0);
        var tasks = new List<FinalTaskDraft>
        {
            Task("P1", "parent", 172051, 900, t0, t0.AddMinutes(20)),
            Task("C1", "child", 824097, 901, childEnd.AddHours(-1), childEnd, "J103", "CN_MACH"),
        };

        PhaseFiveCompression.RepairCrossMaterialInversionsForTest(tasks, Constraints("parent", "child"));

        var parentStart = tasks.Where(x => x.SourceDraftId == "parent").Min(x => x.PlannedStartTime);
        var childMaxEnd = tasks.Where(x => x.SourceDraftId == "child").Max(x => x.PlannedEndTime);
        Assert.True(parentStart >= childMaxEnd,
            $"父开工 {parentStart:O} 应 >= 子完工 {childMaxEnd:O}");
    }

    [Fact]
    public void 后移撞上第三方占用_继续后推到空闲()
    {
        var t0 = new DateTime(2026, 12, 1, 11, 0, 0);
        var childEnd = new DateTime(2026, 12, 4, 13, 0, 0);
        var blockerEnd = new DateTime(2026, 12, 4, 14, 0, 0);
        var tasks = new List<FinalTaskDraft>
        {
            Task("P1", "parent", 172051, 900, t0, t0.AddMinutes(30)),
            Task("C1", "child", 824097, 901, childEnd.AddHours(-1), childEnd, "J103", "CN_MACH"),
            Task("X1", "other", 555, 900, childEnd, blockerEnd),   // 占住父件目标资源
        };

        PhaseFiveCompression.RepairCrossMaterialInversionsForTest(tasks, Constraints("parent", "child"));

        var parent = tasks.Single(x => x.FinalDraftId == "P1");
        var child = tasks.Single(x => x.FinalDraftId == "C1");
        var other = tasks.Single(x => x.FinalDraftId == "X1");

        Assert.True(parent.PlannedStartTime >= child.PlannedEndTime, "父件须在子件完工之后");
        Assert.False(parent.PlannedStartTime < other.PlannedEndTime && other.PlannedStartTime < parent.PlannedEndTime,
            "父件不得与第三方 Task 抢同一资源时段");
    }

    [Fact]
    public void 已满足约束_一个Task都不动()
    {
        var t0 = new DateTime(2026, 12, 1, 8, 0, 0);
        var tasks = new List<FinalTaskDraft>
        {
            Task("C1", "child", 824097, 901, t0, t0.AddHours(1), "J103", "CN_MACH"),
            Task("P1", "parent", 172051, 900, t0.AddHours(2), t0.AddHours(3)),
        };
        var before = tasks.Select(x => (x.PlannedStartTime, x.PlannedEndTime)).ToList();

        PhaseFiveCompression.RepairCrossMaterialInversionsForTest(tasks, Constraints("parent", "child"));

        var after = tasks.Select(x => (x.PlannedStartTime, x.PlannedEndTime)).ToList();
        Assert.Equal(before, after);
    }

    [Fact]
    public void 克隆不漏字段_关键路径与Duration保留()
    {
        var t0 = new DateTime(2026, 12, 1, 11, 0, 0);
        var childEnd = new DateTime(2026, 12, 4, 13, 0, 0);
        var tasks = new List<FinalTaskDraft>
        {
            Task("P1", "parent", 172051, 900, t0, t0.AddMinutes(30)),
            Task("C1", "child", 824097, 901, childEnd.AddHours(-1), childEnd, "J103", "CN_MACH"),
        };

        PhaseFiveCompression.RepairCrossMaterialInversionsForTest(tasks, Constraints("parent", "child"));

        var p = tasks.Single(x => x.FinalDraftId == "P1");
        Assert.True(p.IsCriticalPath, "IsCriticalPath 不得被克隆清零");
        Assert.NotNull(p.Duration);
        Assert.Equal(30m, p.Duration!.Value);
        Assert.Equal(TimeSpan.FromMinutes(30), p.PlannedEndTime - p.PlannedStartTime);
    }

    [Fact]
    public void 带Lag_父件推后量含lag()
    {
        var t0 = new DateTime(2026, 12, 1, 11, 0, 0);
        var childEnd = new DateTime(2026, 12, 4, 13, 0, 0);
        var tasks = new List<FinalTaskDraft>
        {
            Task("P1", "parent", 172051, 900, t0, t0.AddMinutes(30)),
            Task("C1", "child", 824097, 901, childEnd.AddHours(-1), childEnd, "J103", "CN_MACH"),
        };

        PhaseFiveCompression.RepairCrossMaterialInversionsForTest(
            tasks, Constraints("parent", "child", lagMinutes: 60m));

        var p = tasks.Single(x => x.FinalDraftId == "P1");
        Assert.True(p.PlannedStartTime >= childEnd.AddHours(1),
            $"父开工 {p.PlannedStartTime:O} 应 >= 子完工+60min {childEnd.AddHours(1):O}");
    }
}
