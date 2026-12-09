using System;
using System.Collections.Generic;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **DEPORD 失败报文必须说明「实际比的是谁」**（2026-12-08，PV999726 实测缺陷）。
///
/// <para>现场：Phase5 硬校验抛</para>
/// <code>
/// downStart=2026-12-09 16:22:21 … upEnd=2026-11-24 08:24:01 …
/// TaskDependency 违反时间约束：下游开始 2026-12-09 早于上游结束 2026-11-24
/// </code>
/// <para>字面上「12-09 早于 11-24」根本不成立 —— 因为**实际比较对象是共享供给台账的齐套时点
/// `ledgerNeed`**，而旧报文只打印 `upEnd`。这类报文会让排查方向彻底跑偏。</para>
///
/// <para>本用例钉三件事：</para>
/// <list type="number">
///   <item>台账有值时按 `ledgerNeed` 判定（可严于 upEnd）；</item>
///   <item>失败串必须带 `need=` 与 `basis=LEDGER`，并说明 upEnd 只是对照；</item>
///   <item>无台账条目时退回 `upEnd + Lag`，串里是 `basis=UPEND`（零回归）。</item>
/// </list>
/// <para>纯内存，不连库。</para>
/// </summary>
public sealed class K06DepordBasisTests
{
    private static readonly DateTime UpEnd = new(2026, 11, 24, 8, 24, 1);
    private static readonly DateTime DownStart = new(2026, 12, 9, 16, 22, 21);

    private static List<FinalTaskDraft> Tasks(DateTime? downStart = null)
    {
        var start = downStart ?? DownStart;
        return new()
        {
            new()
            {
                FinalDraftId = "UP", SourceDraftId = "999726_7108", MaterialId = 1,
                StageCode = "BJ_MACH", OperationCode = "J703", RouteCode = "NC", PathId = 7,
                ExecutionBatchDraftKey = "EB|999726_7108|001",
                PlannedStartTime = UpEnd.AddHours(-2), PlannedEndTime = UpEnd, Quantity = 1m
            },
            new()
            {
                FinalDraftId = "DOWN", SourceDraftId = "999726_7102", MaterialId = 2,
                StageCode = "CN_ASSY", OperationCode = "M102", RouteCode = "ASSY", PathId = 1,
                ExecutionBatchDraftKey = "EB|999726_7102|001",
                PlannedStartTime = start, PlannedEndTime = start.AddHours(1), Quantity = 1m
            }
        };
    }

    private static List<FinalTaskPeggingDraft> Deps() => new()
    {
        new()
        {
            UpstreamFinalDraftId = "UP",
            DownstreamFinalDraftId = "DOWN",
            UpstreamMaterialId = 1,
            DownstreamMaterialId = 2,
            Quantity = 1m,
            UOM = string.Empty,
            InheritedPriority = 0,
            DependencyType = "ES",
            LagTime = 0m
        }
    };

    /// <summary>台账齐套时点比下游开工更晚 ⇒ 判失败，且报文必须点名台账基准。</summary>
    [Fact]
    public void 台账基准比下游开工晚_失败串必须给need与LEDGER()
    {
        var ledgerNeed = new DateTime(2026, 12, 10, 9, 0, 0);
        var msg = PhaseFiveCompression.CheckTaskDependenciesForTest(
            Tasks(), Deps(),
            new Dictionary<(string Parent, string Child), DateTime>
            {
                [("999726_7102", "999726_7108")] = ledgerNeed
            });

        Assert.NotNull(msg);
        Assert.Contains("DEPORD|", msg!, StringComparison.Ordinal);
        Assert.Contains("need=2026-12-10 09:00:00", msg!, StringComparison.Ordinal);
        Assert.Contains("basis=LEDGER", msg!, StringComparison.Ordinal);
        // 必须明确 upEnd 只是对照，不是判定基准 —— 这正是现场误判的根源。
        Assert.Contains("共享供给台账齐套时点", msg!, StringComparison.Ordinal);
        Assert.Contains("不是本次判定基准", msg!, StringComparison.Ordinal);
    }

    /// <summary>
    /// 2026-12-08：失败串必须并排给出 **P2 当次下界** `downFloor`，用于区分
    /// 「P2 floor 没生效（排程真越序）」与「P2/P5 口径不一致（台账算晚）」。
    /// 缺失时记 `-`，不猜。
    /// </summary>
    [Fact]
    public void 失败串必须带P2下界downFloor_缺失记短横()
    {
        var ledgerNeed = new DateTime(2026, 12, 10, 9, 0, 0);
        var ledger = new Dictionary<(string Parent, string Child), DateTime>
        {
            [("999726_7102", "999726_7108")] = ledgerNeed
        };

        // 有下界 ⇒ 原样输出
        var withFloor = PhaseFiveCompression.CheckTaskDependenciesForTest(
            Tasks(), Deps(), ledger,
            new Dictionary<string, DateTime> { ["999726_7102"] = new DateTime(2026, 12, 9, 8, 0, 0) });
        Assert.NotNull(withFloor);
        Assert.Contains("downFloor=2026-12-09 08:00:00", withFloor!, StringComparison.Ordinal);

        // 无下界 ⇒ 记 "-"，绝不伪造
        var withoutFloor = PhaseFiveCompression.CheckTaskDependenciesForTest(Tasks(), Deps(), ledger);
        Assert.NotNull(withoutFloor);
        Assert.Contains("downFloor=-", withoutFloor!, StringComparison.Ordinal);
    }

    /// <summary>同样两条任务，台账时点早于下游开工 ⇒ 通过（不是"只要有台账就失败"）。</summary>
    [Fact]
    public void 台账基准早于下游开工_通过()
    {
        var msg = PhaseFiveCompression.CheckTaskDependenciesForTest(
            Tasks(), Deps(),
            new Dictionary<(string Parent, string Child), DateTime>
            {
                [("999726_7102", "999726_7108")] = new DateTime(2026, 12, 1, 8, 0, 0)
            });

        Assert.Null(msg);
    }

    /// <summary>无台账条目 ⇒ 退回 upEnd 口径（11-24），下游 12-09 通过；串里用 UPEND。</summary>
    [Fact]
    public void 无台账_退回upEnd口径_零回归()
    {
        Assert.Null(PhaseFiveCompression.CheckTaskDependenciesForTest(Tasks(), Deps()));

        // 构造一个真越序的：下游 11-01 早于上游 11-24 ⇒ 失败且 basis=UPEND
        var early = Tasks(new DateTime(2026, 11, 1, 8, 0, 0));
        var msg = PhaseFiveCompression.CheckTaskDependenciesForTest(early, Deps());
        Assert.NotNull(msg);
        Assert.Contains("basis=UPEND", msg!, StringComparison.Ordinal);
        Assert.DoesNotContain("basis=LEDGER", msg!, StringComparison.Ordinal);
    }
}
