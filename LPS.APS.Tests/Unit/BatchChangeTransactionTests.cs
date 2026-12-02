using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using LPS.APS.Shared.Models;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **K06 最小事务原型**（0号位 执行函 v2.7 §3.1 首个可复核增量）：
/// 真实批成员索引 + 反向边传播 + **先校验后提交** + 失败整体回滚。
///
/// <para>夹具 = **6 Task / 3 层**：
/// 叶子批 `B1`（D 的两条 Task）→ 父 `P1`、`P2`（都消费 D）→ 祖父 `GP`（消费 P1）；
/// 另有共享第三方 `X` 占同一资源。所有时间均为合成值。</para>
///
/// <para><b>本文件不证明</b>：数量/份额/Stage 可用事件（本原型只移时间，见类注释）。</para>
/// </summary>
public class BatchChangeTransactionTests
{
    private static readonly DateTime Work0 = new(2026, 12, 1, 8, 0, 0);
    private static readonly DateTime Work1 = new(2026, 12, 1, 17, 0, 0);

    private static FinalTaskDraft Task(
        string id, string demand, int material, int resource,
        DateTime start, DateTime end, string batch, string op = "M101", string stage = "S1")
        => new()
        {
            FinalDraftId = id,
            SourceDraftId = demand,
            MaterialId = material,
            FactoryId = 1,
            StageCode = stage,
            OperationCode = op,
            ResourceId = resource,
            RouteCode = "R",
            PathId = 1,
            Quantity = 1m,
            PlannedProcessQty = 1m,
            UOM = "PS",
            PlannedStartTime = start,
            PlannedEndTime = end,
            SetupTime = 0m,
            IsCriticalPath = true,
            Duration = (decimal)(end - start).TotalMinutes,
            EffectiveProcessMinutes = (decimal)(end - start).TotalMinutes,
            ExecutionBatchDraftKey = batch
        };

    /// <summary>6 Task / 3 层：叶子批 B1(D1,D2) → 父 P1/P2 → 祖父 GP；另加共享第三方 X。</summary>
    private static List<FinalTaskDraft> SixTasksThreeLayers()
        => new()
        {
            Task("D1", "demand_D", 101, 900, Work0, Work0.AddHours(1), batch: "B1", stage: "S1"),
            Task("D2", "demand_D", 101, 901, Work0, Work0.AddHours(1), batch: "B1", stage: "S1"),
            Task("P1", "demand_P1", 201, 900, Work0.AddHours(1), Work0.AddHours(2), batch: "B2", stage: "S2"),
            Task("P2", "demand_P2", 202, 901, Work0.AddHours(1), Work0.AddHours(2), batch: "B3", stage: "S2"),
            Task("GP", "demand_GP", 301, 902, Work0.AddHours(2), Work0.AddHours(3), batch: "B4", stage: "S3"),
            // 共享第三方：占 900 资源 10:00-11:00（父件 P1 让位时要避开）
            Task("X", "demand_X", 401, 900, Work0.AddHours(2), Work0.AddHours(3), batch: "B9", stage: "S2")
        };

    private static DomainSolveRequest Request(params ExecutionConstraint[] locks)
        => new()
        {
            PlanningEnd = new DateTime(2027, 1, 1),
            ExecutionConstraints = locks
        };

    private static ConstraintContext Ctx()
    {
        var c = new ConstraintContext();
        c.CrossMaterialParentToChildren["demand_P1"] = new List<string> { "demand_D" };
        c.CrossMaterialParentToChildren["demand_P2"] = new List<string> { "demand_D" };
        c.CrossMaterialParentToChildren["demand_GP"] = new List<string> { "demand_P1" };
        foreach (var r in new[] { 900, 901, 902 })
        {
            c.ResourceCalendars[r] = new List<TimeWindow> { new(Work0, Work1) };
        }
        return c;
    }

    /// <summary>正例：叶子批整体后移 2h ⇒ 两个父件与祖父同事务内一起后移，且无资源重叠。</summary>
    [Fact]
    public void 叶子批后移_父件与祖父同事务传播_无重叠()
    {
        var tasks = SixTasksThreeLayers();
        var newStart = Work0.AddHours(2);

        var ok = BatchChangeTransaction.TryApply(
            tasks, Request(), Ctx(), "B1", newStart, out var refusal);

        Assert.True(ok, refusal);

        var d1 = tasks.Single(t => t.FinalDraftId == "D1");
        var d2 = tasks.Single(t => t.FinalDraftId == "D2");
        var p1 = tasks.Single(t => t.FinalDraftId == "P1");
        var p2 = tasks.Single(t => t.FinalDraftId == "P2");
        var gp = tasks.Single(t => t.FinalDraftId == "GP");

        Assert.True(d1.PlannedStartTime >= newStart);
        Assert.True(d2.PlannedStartTime >= newStart);

        // ★ 真实边：父开工 >= 子完工（D→P1、D→P2），祖父 >= 父完工（P1→GP）
        var dEnd = new[] { d1.PlannedEndTime, d2.PlannedEndTime }.Max();
        Assert.True(p1.PlannedStartTime >= dEnd, $"P1 {p1.PlannedStartTime:O} < 子件完工 {dEnd:O}");
        Assert.True(p2.PlannedStartTime >= dEnd, $"P2 {p2.PlannedStartTime:O} < 子件完工 {dEnd:O}");
        Assert.True(gp.PlannedStartTime >= p1.PlannedEndTime, "GP 应随 P1 后移");

        AssertNoOverlap(tasks, 900);
        AssertNoOverlap(tasks, 901);
        AssertNoOverlap(tasks, 902);
    }

    /// <summary>反例：父件被锁定 ⇒ **整次变化撤销**，一个 Task 都不动（原子）。</summary>
    [Fact]
    public void 父件不可移动_整次变化撤销_全表不变()
    {
        var tasks = SixTasksThreeLayers();
        var before = tasks.Select(t => (t.PlannedStartTime, t.PlannedEndTime)).ToList();

        var ok = BatchChangeTransaction.TryApply(
            tasks, Request(new ExecutionConstraint { DraftId = "demand_P1", ConstraintType = "LOCK" }),
            Ctx(), "B1", Work0.AddHours(2), out var refusal);

        Assert.False(ok);
        Assert.Contains("K06_IMMOVABLE", refusal);
        Assert.Equal(before, tasks.Select(t => (t.PlannedStartTime, t.PlannedEndTime)).ToList());
    }

    /// <summary>反例：种子批不存在 ⇒ 拒绝且不改。</summary>
    [Fact]
    public void 批不存在_拒绝且不改()
    {
        var tasks = SixTasksThreeLayers();
        var before = tasks.Select(t => (t.PlannedStartTime, t.PlannedEndTime)).ToList();

        var ok = BatchChangeTransaction.TryApply(
            tasks, Request(), Ctx(), "B_NOT_EXIST", Work0.AddHours(2), out var refusal);

        Assert.False(ok);
        Assert.Contains("K06_NO_SEED_MEMBERS", refusal);
        Assert.Equal(before, tasks.Select(t => (t.PlannedStartTime, t.PlannedEndTime)).ToList());
    }

    /// <summary>真实批成员索引：按 `ExecutionBatchDraftKey` 分组，**不按 SourceDraftId 折叠**。</summary>
    [Fact]
    public void 批成员索引_按物理批键分组()
    {
        var members = BatchChangeTransaction.BuildBatchMembers(SixTasksThreeLayers());

        Assert.Equal(2, members["B1"].Count);      // 同一物理批两条 Task
        Assert.Single(members["B2"]);
        Assert.Single(members["B3"]);
        Assert.Single(members["B4"]);
        Assert.DoesNotContain("demand_D", members.Keys);   // 绝不按需求键折叠
    }

    private static void AssertNoOverlap(List<FinalTaskDraft> tasks, int resource)
    {
        var windows = tasks
            .Where(t => t.ResourceId == resource)
            .Select(t => (t.FinalDraftId, Start: t.PlannedStartTime.AddMinutes(-(double)t.SetupTime), End: t.PlannedEndTime))
            .Where(w => w.End > w.Start)
            .OrderBy(w => w.Start)
            .ToList();
        for (var i = 1; i < windows.Count; i++)
        {
            Assert.False(
                windows[i].Start < windows[i - 1].End,
                $"资源 {resource}：{windows[i - 1].FinalDraftId} 与 {windows[i].FinalDraftId} 重叠");
        }
    }
}
