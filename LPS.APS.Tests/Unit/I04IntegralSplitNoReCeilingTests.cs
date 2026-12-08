using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using LPS.APS.Shared.Models;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// I-04 / FRZ-01 N-07：**已成批的正整数 EB 再拆时，子批仍为整数且总量守恒，不得再次 Ceiling**。
///
/// <para>反例口径（0号位 v2.14 §1 I-04）：已落定的执行批 `8` 再拆两份 ⇒ 必须 `4+4=8`；
/// 若对每一份单独 `Ceiling` 或按整需求重新分批，就会得出 `5+5=10`。本用例锁「总量守恒 + 各份正整数」。</para>
/// </summary>
public sealed class I04IntegralSplitNoReCeilingTests
{
    private static readonly DateTime T0 = new(2026, 12, 7, 8, 0, 0, DateTimeKind.Unspecified);

    private static List<FinalTaskDraft> Split(decimal net, int splitAlternativeCount)
    {
        var demand = new LogicalProductionDemand
        {
            LogicalDemandKey = "P002_1",
            PlanVersionId = 1,
            DomainKey = "FAMILY_TEST",
            AllocationSequence = 1,
            DemandKey = "D2",
            MaterialId = 1,
            FactoryId = 1,
            StartStageCode = "S1",
            NetOutputQty = net,
            PlannedProcessQty = net,
            RequiredAvailableTime = T0.AddDays(30),
            DemandSequence = 1,
            IsContinuation = false,
            QuantityAuthority = QuantityAuthorityValues.None,
        };

        var op = new OperationNode
        {
            StageCode = "S1",
            OperationCode = "OP10",
            StandardDuration = 60m,
            ProductionDepartmentId = 1,
            RouteCode = "R",
            PathId = 1,
        };

        var constraints = new ConstraintContext();
        constraints.ResourceCapacityFactors[
            new EligibilityLookupKey(1, 1, "R", 1, "OP10")] = new Dictionary<int, decimal> { [1] = 1m };
        constraints.ResourceCalendars[1] = new List<TimeWindow> { new(T0, T0.AddDays(30)) };

        var occupancy = new Dictionary<int, List<TimeWindow>>();
        var repair = new PhaseFourLocalRepair();
        return repair.TrySplitOperationForTest(
            demand, op, "EB|P002_1|001", new List<int> { 1 }, T0,
            constraints, occupancy, T0.AddDays(30), splitAlternatives: splitAlternativeCount, minBatchQty: 0.1m);
    }

    [Fact]
    public void 整数批8再拆两份_子批为整数且总量守恒不得再Ceiling()
    {
        var tasks = Split(net: 8m, splitAlternativeCount: 2);

        Assert.NotEmpty(tasks);
        var quantities = tasks.Select(t => t.Quantity).ToList();
        Assert.All(quantities, q => Assert.Equal(decimal.Truncate(q), q));   // 全整数
        Assert.All(quantities, q => Assert.True(q > 0m, "子批量必须为正"));
        Assert.Equal(8m, quantities.Sum());                                 // 再 Ceiling 会变 10
    }

    [Fact]
    public void 整数批13再拆三份_总量仍为13()
    {
        var tasks = Split(net: 13m, splitAlternativeCount: 3);

        Assert.NotEmpty(tasks);
        var quantities = tasks.Select(t => t.Quantity).ToList();
        Assert.All(quantities, q => Assert.Equal(decimal.Truncate(q), q));
        Assert.All(quantities, q => Assert.True(q > 0m, "子批量必须为正"));
        Assert.Equal(13m, quantities.Sum());                                // 逐份进位会变 15
    }
}
