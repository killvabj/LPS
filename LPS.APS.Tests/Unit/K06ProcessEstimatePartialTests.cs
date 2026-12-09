using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **0号位 v2.24 §5：有行被拒时不得把「部分时长」当成「整条需求时长」。**
///
/// <para>旧行为：只要还有合法行且 total&gt;0 就 `HasDuration=true / FINITE_DURATION`，
/// 于是「同一身份两必要 Stage、一缺参」会把剩下的时长当成整条需求的时长与日期。</para>
///
/// <para>现行为：保留 `Minutes`（已证实部分）作为证据，但 `HasDuration=false`、
/// `Nature=PARTIAL_EVIDENCE`、`IsPartial=true` —— 任何消费者都不得据此声称完整。</para>
///
/// <para>纯内存、不连库、不跑求解器。</para>
/// </summary>
public sealed class K06ProcessEstimatePartialTests
{
    private const string Demand = "D1";

    private static ProcessEstimateInput Row(string stage, params ProcessEstimateOpInput[] ops) => new()
    {
        LogicalDemandKey = Demand,
        StageCode = stage,
        AllocationSequence = 1,
        Ops = ops
    };

    private static ProcessEstimateOpInput Op(decimal remaining, decimal seconds) => new()
    {
        OperationName = "OP1",
        OperationCode = "OP1",
        RemainingQty = remaining,
        DurationSeconds = seconds
    };

    private static DomainSolveRequest Request(params ProcessEstimateInput[] rows) => new()
    {
        ProcessEstimates = rows
    };

    /// <summary>两必要 Stage、其中一缺参 ⇒ 只能算部分证据，不得声称完整时长。</summary>
    [Fact]
    public void 有行被拒_只能算部分证据_不得声称完整时长()
    {
        var estimate = ProcessEstimateResolver.BuildForDemand(
            Request(
                Row("S1", Op(10m, 60m)),        // 有效：10 件 × 60 秒 = 10 分钟
                Row("S2")),                     // Ops 为空 ⇒ 被拒（OPS_EMPTY）
            Demand);

        Assert.True(estimate.IsPartial);
        Assert.False(estimate.HasDuration, "有 Stage 缺参却声称完整时长 —— 等于把部分当全部");
        Assert.Equal("PARTIAL_EVIDENCE", estimate.Nature);

        // 已证实的部分仍保留作证据，不丢。
        Assert.Equal(10m, estimate.Minutes);

        // 缺参原因如实带出。
        Assert.Contains(estimate.Issues, i => i.Contains("OPS_EMPTY", StringComparison.Ordinal));
    }

    /// <summary>对照：全部行都有效 ⇒ 正常给出完整时长（零回归）。</summary>
    [Fact]
    public void 无行被拒_正常给出完整时长()
    {
        var estimate = ProcessEstimateResolver.BuildForDemand(
            Request(Row("S1", Op(10m, 60m))),
            Demand);

        Assert.False(estimate.IsPartial);
        Assert.True(estimate.HasDuration);
        Assert.Equal("FINITE_DURATION", estimate.Nature);
        Assert.Equal(10m, estimate.Minutes);
        Assert.Empty(estimate.Issues);
    }
}
