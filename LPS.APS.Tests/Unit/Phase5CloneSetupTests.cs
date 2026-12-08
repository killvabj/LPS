using System;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **P5 默认路径 Setup 落账回归锁**（0号位 执行函 v2.11 §5）。
///
/// <para>逐字：「L3205–3229 传新 Setup 给 `CloneTaskWithTimes`，L3237–3272 函数却直接
/// `SetupTime=task.SetupTime`、`SetupSource=task.SetupSource`，**完全忽略参数**…
/// 这是当前默认路径已证错误，立即局部修复。」</para>
///
/// <para>本文件钉住：传入新 Setup ⇒ 克隆结果必须用它；不传 ⇒ 回落原任务值（不把「没传」当 0）。</para>
/// </summary>
public class Phase5CloneSetupTests
{
    private static readonly DateTime T0 = new(2026, 12, 1, 8, 0, 0);

    private static FinalTaskDraft Task(decimal setupTime, string? setupSource)
        => new()
        {
            FinalDraftId = "T1",
            SourceDraftId = "d1",
            MaterialId = 1,
            FactoryId = 1,
            StageCode = "S1",
            OperationCode = "OP10",
            Quantity = 1m,
            PlannedProcessQty = 1m,
            UOM = "PS",
            PlannedStartTime = T0,
            PlannedEndTime = T0.AddHours(1),
            SetupTime = setupTime,
            SetupSource = setupSource
        };

    // ── ① 传入新 Setup ⇒ 必须落账（旧实现写死原值，本用例整改前红） ──
    [Fact]
    public void 传入新Setup_必须落账()
    {
        var original = Task(setupTime: 5m, setupSource: "DEFAULT");

        var cloned = PhaseFiveCompression.CloneTaskWithTimes(
            original, T0.AddHours(2), T0.AddHours(3), setupMinutes: 20m, setupSource: "EXACT");

        Assert.Equal(20m, cloned.SetupTime);
        Assert.Equal("EXACT", cloned.SetupSource);
        Assert.Equal(T0.AddHours(2), cloned.PlannedStartTime);
        Assert.Equal(T0.AddHours(3), cloned.PlannedEndTime);
        // 原对象不得被改
        Assert.Equal(5m, original.SetupTime);
    }

    // ── ② 不传 Setup ⇒ 回落原值，不把「未传」解释成 0 ──
    [Fact]
    public void 未传Setup_回落原值而不是零()
    {
        var original = Task(setupTime: 5m, setupSource: "DEFAULT");

        var cloned = PhaseFiveCompression.CloneTaskWithTimes(original, T0.AddHours(2), T0.AddHours(3));

        Assert.Equal(5m, cloned.SetupTime);
        Assert.Equal("DEFAULT", cloned.SetupSource);
    }

    // ── ③ 其余身份/数量字段原样保留（克隆不得丢字段） ──
    [Fact]
    public void 克隆保留身份与数量字段()
    {
        var original = new FinalTaskDraft
        {
            FinalDraftId = "T1",
            SourceDraftId = "d1",
            MaterialId = 1,
            FactoryId = 1,
            StageCode = "S1",
            OperationCode = "OP10",
            Quantity = 7m,
            PlannedProcessQty = 7m,
            UOM = "PS",
            PlannedStartTime = T0,
            PlannedEndTime = T0.AddHours(1),
            SetupTime = 5m,
            SetupSource = "DEFAULT",
            ExecutionBatchDraftKey = "EB1",
            StageExecutionBatchDraftKey = "SEB1",
            StageExecutionBatchQty = 7m,
            Priority = 3,
            IsVirtual = false,
            ExistingMESPlanReleaseId = 42L
        };

        var cloned = PhaseFiveCompression.CloneTaskWithTimes(
            original, T0.AddHours(2), T0.AddHours(3), setupMinutes: 20m, setupSource: "EXACT");

        Assert.Equal("T1", cloned.FinalDraftId);
        Assert.Equal(7m, cloned.Quantity);
        Assert.Equal(7m, cloned.PlannedProcessQty);
        Assert.Equal("EB1", cloned.ExecutionBatchDraftKey);
        Assert.Equal("SEB1", cloned.StageExecutionBatchDraftKey);
        Assert.Equal(7m, cloned.StageExecutionBatchQty);
        Assert.Equal(3, cloned.Priority);
        Assert.Equal(42L, cloned.ExistingMESPlanReleaseId);
    }
}
