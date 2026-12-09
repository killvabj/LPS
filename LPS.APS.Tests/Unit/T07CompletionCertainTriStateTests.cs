using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **T-07（09 验收包 v2.5）三态验收**：`CompletionTimeCertain` = true / false / null。
///
/// <para>契约（`OrderOnTimeRateEvaluator.FromSolveResult` 注释逐字）：</para>
/// <list type="bullet">
///   <item>`null` ＝ 未标注 ⇒「按现状」当**可信**；</item>
///   <item>只有显式 `false` 才判**不可信**；</item>
///   <item>缺完成事实 ⇒ `CompletionTime=null`、行**不得丢**（丢行会把"没排下"洗成"不存在"）。</item>
/// </list>
/// </summary>
public sealed class T07CompletionCertainTriStateTests
{
    private static readonly DateTime T = new(2026, 12, 25, 10, 0, 0);

    private static LogicalProductionDemand Demand(string key) => new()
    {
        LogicalDemandKey = key,
        DemandKey = "ORDER_" + key,
        DomainKey = "D",
        OrderId = 1L,
        IsRootDemand = true,
        MaterialId = 100,
        NetOutputQty = 10m,
        PlannedProcessQty = 10m
    };

    private static DemandCompletionFact Fact(string key, bool? certain) => new()
    {
        LogicalDemandKey = key,
        CompletionTime = T,
        CompletionTimeCertain = certain
    };

    [Fact]
    public void 三态_true可信_false不可信_null按现状可信_缺事实不丢行()
    {
        var demands = new List<LogicalProductionDemand>
        {
            Demand("D-TRUE"), Demand("D-FALSE"), Demand("D-NULL"), Demand("D-MISSING")
        };
        var completions = new List<DemandCompletionFact>
        {
            Fact("D-TRUE", true), Fact("D-FALSE", false), Fact("D-NULL", null)
        };

        var result = OrderOnTimeRateEvaluator.FromSolveResult(demands, completions);

        Assert.Equal(4, result.Count);   // 缺事实的行不得丢

        var byKey = result.ToDictionary(r => r.LogicalDemandKey);
        Assert.True(byKey["D-TRUE"].CompletionTimeCertain);
        Assert.False(byKey["D-FALSE"].CompletionTimeCertain);
        Assert.True(byKey["D-NULL"].CompletionTimeCertain);      // null ⇒ 按现状可信
        Assert.Null(byKey["D-MISSING"].CompletionTime);          // 未完成
        Assert.True(byKey["D-MISSING"].CompletionTimeCertain);
    }
}
