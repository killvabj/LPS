using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;
using RoutingOperation = LPS.APS.Core.Entities.APS.RoutingOperation;
using OperationResourceEligibility = LPS.APS.Core.Entities.APS.OperationResourceEligibility;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **取消 / 预算退出后的完整状态恢复**（0号位 v2.17 §3）。
///
/// <list type="number">
///   <item><b>取消</b>：令牌已取消 ⇒ `SolveAsync` 抛取消异常，**不返回半成品结果**；</item>
///   <item><b>恢复</b>：紧接着用同一 solver 实例、同一请求再跑一次 ⇒ 必须得到与「从未取消过」完全一致的合法结果
///     （证明取消没有留下跨 Run 的残留状态：占用表、产品时间线、计数器、静态缓存等）。</item>
/// </list>
///
/// <para>纯内存、合成夹具，不连库。</para>
/// </summary>
public class K06CancelRecoveryTests
{
    private static readonly DateTime D0 = new(2026, 12, 19, 8, 0, 0);
    private static readonly DateTime D1 = new(2026, 12, 30, 0, 0, 0);
    private const int DeptId = 100;
    private const int ResourceId = 1;
    private const string Stage = "STAGE1";
    private const string OpCode = "OP10";

    [Fact]
    public async Task 取消后不返回半成品_同一实例重跑结果与未取消一致()
    {
        var solver = new FiniteCapacitySolver();

        // 基线：从未取消过的结果（用另一个实例算，避免把「第一次跑留下的状态」当基线）。
        var expected = await new FiniteCapacitySolver().SolveAsync(Build());
        Assert.True(expected.Success, expected.ErrorMessage);
        Assert.Equal(2, expected.FinalTasks.Count);

        // ① 已取消的令牌 ⇒ 必须抛取消异常，不得返回半成品。
        using (var cts = new CancellationTokenSource())
        {
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => solver.SolveAsync(Build(), cts.Token));
        }

        // ② 同一 solver 实例再跑一次 ⇒ 结果与基线逐值一致（取消未留下残留状态）。
        var after = await solver.SolveAsync(Build());
        Assert.True(after.Success, after.ErrorMessage);
        Assert.Equal(
            expected.FinalTasks.Select(TaskKey).OrderBy(k => k, StringComparer.Ordinal),
            after.FinalTasks.Select(TaskKey).OrderBy(k => k, StringComparer.Ordinal));
    }

    private static string TaskKey(FinalTaskDraft t)
        => $"{t.SourceDraftId}|{t.ResourceId}|{t.PlannedStartTime:O}|{t.PlannedEndTime:O}|{t.Quantity}";

    private static DomainSolveRequest Build()
    {
        var demands = new[]
        {
            Demand("d1", 1),
            Demand("d2", 2)
        };

        return new DomainSolveRequest
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = D0,
            PlanningEnd = D1,
            LogicalProductionDemands = demands.ToList(),
            RoutingOperations = new List<RoutingOperation>
            {
                new()
                {
                    MaterialId = 1, ProductionDepartmentId = DeptId, RouteCode = "DEFAULT", PathId = 1,
                    OperationCode = OpCode, StageCode = Stage, StandardDuration = 3600m, SetupTime = 0m
                }
            },
            OperationResourceEligibility = new List<OperationResourceEligibility>
            {
                new()
                {
                    MaterialId = 1, ProductionDepartmentId = DeptId, RouteCode = "DEFAULT",
                    OperationCode = OpCode, ResourceId = ResourceId, Priority = 1, CapacityFactor = 1m
                }
            },
            MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = 1, StageCode = Stage, ProductionDepartmentId = DeptId }
            },
            Resources = new List<ResourceDefinition>
            {
                new() { ResourceId = ResourceId, ResourceCode = "R1", FactoryCode = "F1", Capacity = 1m }
            },
            CalendarSlots = new List<ResourceCalendarSlot>
            {
                new() { ResourceId = ResourceId, Start = D0, End = D0.AddHours(8), IsAvailable = true }
            },
            MaterialConstraints = new List<MaterialAvailabilitySlice>
            {
                new() { AllocationSequence = 1, MaterialId = 1, FactoryId = 1, Quantity = 1000m, AvailableTime = D0 },
                new() { AllocationSequence = 2, MaterialId = 1, FactoryId = 1, Quantity = 1000m, AvailableTime = D0 }
            },
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters { SchedulingDirection = "FORWARD" },
                BatchPolicies = TestBatchPolicy.Permissive(new[] { 1 }, DeptId)
            }
        };
    }

    private static LogicalProductionDemand Demand(string key, int seq)
        => new()
        {
            LogicalDemandKey = key,
            PlanVersionId = 1L,
            DomainKey = "DOMAIN",
            AllocationSequence = seq,
            DemandKey = key,
            MaterialId = 1,
            FactoryId = 1,
            StartStageCode = Stage,
            NetOutputQty = 1m,
            PlannedProcessQty = 1m,
            RequiredAvailableTime = D1,
            DemandSequence = seq
        };
}
