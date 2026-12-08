using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Application.Services;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **0号位 v2.22 §5：`ResultNature` 的空串合同核验**。
///
/// <para>核验结论（本文件用测试钉住）：</para>
/// <list type="number">
///   <item>`ResultNature` **没有物理列** —— 08 DDL v5.1.8.12 里 0 次出现，07 v5.1.19 无该字段
///     ⇒ 空串**不可能**撞 `CK_ADSTR_ResultType`（那条 CHECK 只管 `ResultType` 的两值）。</item>
///   <item>落库的 `ResultType` **只由「有无真实 Task」决定**（`DemandStageTimingProjector`），
///     **从不读 `ResultNature`** ⇒ 空串不会被翻译成 `FINITE_CAPACITY`，也不会写出非法枚举值。</item>
///   <item>无段的需求**不产 A34 行**（`StageSegmentsJson` NOT NULL 且合同禁止伪造段）
///     ⇒ 空串对应的那些需求根本不会进结果表。</item>
///   <item>「为什么不可判」由 `UntimedStages`（5 值 `UntimedStageReasons`）承载，不靠本字段猜。</item>
/// </list>
///
/// <para>本文件只做**只读核验**，不新增第四枚举、不放宽 CHECK、不改 Core 合同。</para>
/// </summary>
public sealed class K06ResultNatureContractTests
{
    private static readonly DateTime D0 = new(2026, 12, 29, 8, 0, 0);
    private const int Pv = 1;
    private const int Run = 1;
    private const string Domain = "DOMAIN";

    /// <summary>不可判（无段 + 无末端 Task）⇒ 空串；空串**不产 A34 行**，故不会写出非法 ResultType。</summary>
    [Fact]
    public void 无段无末端Task_空串_且不产A34行()
    {
        var demand = Demand("D1", net: 10m);

        var fact = new DemandCompletionFact
        {
            LogicalDemandKey = "D1",
            MaterialId = 901,
            AllocationSequence = 1,
            CompletionTime = D0,
            CompletionTimeCertain = false,
            ResultNature = string.Empty,          // 不可判
            TerminalFinalDraftId = null,
            StageTimings = Array.Empty<StageTimingSegmentFact>(),
            UntimedStages = new[]
            {
                new UntimedStageFact { StageCode = "S1", Reason = UntimedStageReasons.NoWorkWindow }
            }
        };

        // ① 我们的出口必须是空串（不是 FINITE_CAPACITY，也不是新造的第四值）。
        Assert.Equal(string.Empty, fact.ResultNature);
        Assert.DoesNotContain(fact.ResultNature,
            new[] { ResultNatureValues.FiniteCapacity, ResultNatureValues.OpAverageEstimate, ResultNatureValues.StageLtFallback });

        // ② 不可判必须有可追溯原因，不能只留一个空值。
        Assert.NotEmpty(fact.UntimedStages);

        // ③ 投影器：无段 ⇒ 不产行（这正是「空串不会写出非法枚举」的机制）。
        var projected = DemandStageTimingProjector.Project(
            Pv, Run, Domain,
            new[] { demand },
            new[] { fact },
            demandKeysWithTask: new HashSet<string>(StringComparer.Ordinal));

        Assert.Empty(projected.Rows);
        Assert.Equal(1, projected.DemandsWithoutSegments);
    }

    /// <summary>有段无 Task ⇒ `STAGE_LT_FALLBACK`，落库 `ResultType=TIMING_ONLY`（合法两值之一）。</summary>
    [Fact]
    public void 有段无Task_ResultType为TIMING_ONLY()
    {
        var demand = Demand("D2", net: 10m);
        var fact = new DemandCompletionFact
        {
            LogicalDemandKey = "D2",
            MaterialId = 901,
            AllocationSequence = 1,
            CompletionTime = D0.AddHours(4),
            CompletionTimeCertain = true,
            ResultNature = ResultNatureValues.StageLtFallback,
            StageTimings = new[] { Segment("S1") }
        };

        var projected = DemandStageTimingProjector.Project(
            Pv, Run, Domain,
            new[] { demand },
            new[] { fact },
            demandKeysWithTask: new HashSet<string>(StringComparer.Ordinal));

        var row = Assert.Single(projected.Rows);
        Assert.Equal(DemandStageTimingResultType.TimingOnly, row.ResultType);
    }

    /// <summary>
    /// 有 Task ⇒ `TASK_WITH_TIMING`；**把 `ResultNature` 改成空串，`ResultType` 仍然不变**
    /// —— 证明落库枚举只认「有无 Task」，与 `ResultNature` 正交。
    /// </summary>
    [Fact]
    public void 有Task_ResultType为TASK_WITH_TIMING_与ResultNature正交()
    {
        var demand = Demand("D3", net: 10m);
        var fact = new DemandCompletionFact
        {
            LogicalDemandKey = "D3",
            MaterialId = 901,
            AllocationSequence = 1,
            CompletionTime = D0.AddHours(2),
            CompletionTimeCertain = true,
            ResultNature = string.Empty,          // 故意置空，验证不影响落库枚举
            TerminalFinalDraftId = "T1",
            StageTimings = new[] { Segment("S1") }
        };

        var projected = DemandStageTimingProjector.Project(
            Pv, Run, Domain,
            new[] { demand },
            new[] { fact },
            demandKeysWithTask: new HashSet<string>(new[] { "D3" }, StringComparer.Ordinal));

        var row = Assert.Single(projected.Rows);
        Assert.Equal(DemandStageTimingResultType.TaskWithTiming, row.ResultType);

        // 落库枚举永远是合法两值之一。
        Assert.Contains(row.ResultType,
            new[] { DemandStageTimingResultType.TimingOnly, DemandStageTimingResultType.TaskWithTiming });
    }

    private static LogicalProductionDemand Demand(string key, decimal net)
        => new()
        {
            LogicalDemandKey = key,
            PlanVersionId = Pv,
            DomainKey = Domain,
            AllocationSequence = 1,
            DemandKey = key,
            MaterialId = 901,
            FactoryId = 1,
            StartStageCode = "S1",
            NetOutputQty = net,
            PlannedProcessQty = net,
            RequiredAvailableTime = D0.AddDays(30),
            DemandSequence = 1,
            QuantityAuthority = QuantityAuthorityValues.None
        };

    private static StageTimingSegmentFact Segment(string stage)
        => new()
        {
            StageCode = stage,
            StartTime = D0,
            EndTime = D0.AddHours(1),
            LeadTimeHours = 1m,
            ApplicableInputQty = 10m,
            IsTrusted = true
        };
}
