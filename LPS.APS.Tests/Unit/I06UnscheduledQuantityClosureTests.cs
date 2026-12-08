using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;
using RoutingOperation = LPS.APS.Core.Entities.APS.RoutingOperation;
using OperationResourceEligibility = LPS.APS.Core.Entities.APS.OperationResourceEligibility;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **I-06：全部 U&gt;0 出口的逐需求三量守恒**（0号位 v2.17 §4「本方全部 U&gt;0 出口」）。
///
/// <para>同一域内三种结局并存，逐需求断言 <c>已落定净量 + UnscheduledQty = NetOutputQty</c>：</para>
/// <list type="number">
///   <item><b>完全落定</b>：不出现未排记录，Task 净量 = Q；</item>
///   <item><b>部分落定</b>：只剩没排下的那批计入 U（**不得报全量**），且带可读原因；</item>
///   <item><b>完全未排</b>：U = Q，且带可读原因。</item>
/// </list>
///
/// <para>这正是「部分未排不得写全单完成，也不得把整单记成未排」的判别点。
/// 纯内存、合成夹具，不连库。</para>
/// </summary>
public class I06UnscheduledQuantityClosureTests
{
    private static readonly DateTime D0 = new(2026, 12, 20, 8, 0, 0);
    private static readonly DateTime D1 = new(2026, 12, 30, 0, 0, 0);
    private const int DeptId = 100;
    private const string Stage = "STAGE1";
    private const string OpCode = "OP10";

    [Fact]
    public async Task 完全落定与部分落定与完全未排_逐需求三量守恒()
    {
        var result = await new FiniteCapacitySolver().SolveAsync(Build());

        Assert.True(result.Success, result.ErrorMessage);

        // ── d_ok：完全落定 ──
        var okTasks = result.FinalTasks.Where(t => t.SourceDraftId == "d_ok").ToList();
        Assert.NotEmpty(okTasks);
        Assert.Equal(10m, okTasks.Sum(t => t.Quantity));
        Assert.DoesNotContain(result.UnscheduledTasks, u => u.DraftId == "d_ok");

        // ── d_part：部分落定（多批，日历只装得下其中一部分）──
        //   ⚠ 不钉死「落定多少件」—— 具体切分由批量策略内部决定（实测会按 min/max 切成不同形状），
        //     这里钉的是**语义**：确实是部分（既不为 0 也不为全量），且 U = Q − 已落定。
        var partLanded = result.FinalTasks.Where(t => t.SourceDraftId == "d_part").Sum(t => t.Quantity);
        Assert.True(partLanded > 0m && partLanded < 120m,
            $"d_part 应为部分落定，实际落定 {partLanded}；tasks="
            + string.Join(";", result.FinalTasks.Where(t => t.SourceDraftId == "d_part")
                .Select(t => $"{t.Quantity}@{t.PlannedStartTime:HH:mm}")));

        var partU = Assert.Single(result.UnscheduledTasks.Where(u => u.DraftId == "d_part"));
        Assert.Equal(120m - partLanded, partU.UnscheduledQty);   // 只报没排下的，不是全量 120
        Assert.False(string.IsNullOrWhiteSpace(partU.Reason));

        // ── d_none：完全未排（无日历）──
        Assert.DoesNotContain(result.FinalTasks, t => t.SourceDraftId == "d_none");
        var noneU = Assert.Single(result.UnscheduledTasks.Where(u => u.DraftId == "d_none"));
        Assert.Equal(40m, noneU.UnscheduledQty);
        Assert.False(string.IsNullOrWhiteSpace(noneU.Reason));

        // ── 逐需求守恒：已落定净量 + U = Q ──
        foreach (var demand in result.FinalTasks.Select(t => t.SourceDraftId)
                     .Concat(result.UnscheduledTasks.Select(u => u.DraftId))
                     .Distinct(StringComparer.Ordinal))
        {
            var q = demand == "d_ok" ? 10m : demand == "d_part" ? 120m : 40m;
            var landed = result.FinalTasks.Where(t => t.SourceDraftId == demand).Sum(t => t.Quantity);
            var unscheduled = result.UnscheduledTasks.Where(u => u.DraftId == demand).Sum(u => u.UnscheduledQty);
            Assert.Equal(q, landed + unscheduled);
        }
    }

    /// <summary>
    /// R1（d_ok 10 件，够用）／R2（d_part 120 件拆 2×60，只有 60 分钟窗）／R3（d_none 无日历）。
    /// 标准工时 60s/件 ⇒ 1 分钟/件。
    /// </summary>
    private static DomainSolveRequest Build()
        => new()
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = D0,
            PlanningEnd = D1,
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                Demand("d_ok", materialId: 1, resourceId: 1, seq: 1, qty: 10m),
                Demand("d_part", materialId: 2, resourceId: 2, seq: 2, qty: 120m),
                Demand("d_none", materialId: 3, resourceId: 3, seq: 3, qty: 40m)
            },
            RoutingOperations = new List<RoutingOperation>
            {
                Op(1), Op(2), Op(3)
            },
            OperationResourceEligibility = new List<OperationResourceEligibility>
            {
                Elig(1, 1), Elig(2, 2), Elig(3, 3)
            },
            MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = 1, StageCode = Stage, ProductionDepartmentId = DeptId },
                new() { MaterialId = 2, StageCode = Stage, ProductionDepartmentId = DeptId },
                new() { MaterialId = 3, StageCode = Stage, ProductionDepartmentId = DeptId }
            },
            Resources = new List<ResourceDefinition>
            {
                new() { ResourceId = 1, ResourceCode = "R1", FactoryCode = "F1", Capacity = 1m },
                new() { ResourceId = 2, ResourceCode = "R2", FactoryCode = "F1", Capacity = 1m },
                new() { ResourceId = 3, ResourceCode = "R3", FactoryCode = "F1", Capacity = 1m }
            },
            CalendarSlots = new List<ResourceCalendarSlot>
            {
                // d_ok：10 分钟足够
                new() { ResourceId = 1, Start = D0, End = D0.AddHours(1), IsAvailable = true },
                // d_part：只有 60 分钟 ⇒ 2 批里只装得下 1 批
                new() { ResourceId = 2, Start = D0, End = D0.AddHours(1), IsAvailable = true },
                // d_none：刻意不给日历
            },
            MaterialConstraints = new List<MaterialAvailabilitySlice>
            {
                new() { AllocationSequence = 1, MaterialId = 1, FactoryId = 1, Quantity = 1000m, AvailableTime = D0 },
                new() { AllocationSequence = 2, MaterialId = 1, FactoryId = 1, Quantity = 1000m, AvailableTime = D0 },
                new() { AllocationSequence = 3, MaterialId = 1, FactoryId = 1, Quantity = 1000m, AvailableTime = D0 }
            },
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters { SchedulingDirection = "FORWARD" },
                BatchPolicies = new[]
                {
                    // 只有 d_part 的物料 2 限批（60 件一批，120 ⇒ 2 批）；
                    // 物料 1/3 用宽松策略，避免「10 件撞 min=60」被误判成策略冲突。
                    TestBatchPolicy.Permissive(1, DeptId)[0],
                    new BatchPolicyRuleSnapshot
                    {
                        MaterialId = 2, ProductionDepartmentId = DeptId,
                        MinExecutionBatchQty = 60m, MaxExecutionBatchQty = 60m,
                        AllowSplit = true, AllowMerge = false
                    },
                    TestBatchPolicy.Permissive(3, DeptId)[0]
                }
            }
        };

    private static LogicalProductionDemand Demand(string key, int materialId, int resourceId, int seq, decimal qty)
        => new()
        {
            LogicalDemandKey = key,
            PlanVersionId = 1L,
            DomainKey = "DOMAIN",
            AllocationSequence = seq,
            DemandKey = key,
            MaterialId = materialId,
            FactoryId = 1,
            StartStageCode = Stage,
            // 资源资格按 (Material,Dept,Route,Op) 建索引 ⇒ 三个需求共用同一资格行，
            // 故用 PreferredResourceId 把每个需求钉到各自资源上。
            PreferredResourceId = resourceId,
            NetOutputQty = qty,
            PlannedProcessQty = qty,
            RequiredAvailableTime = D1,
            DemandSequence = seq
        };

    private static RoutingOperation Op(int materialId) => new()
    {
        MaterialId = materialId, ProductionDepartmentId = DeptId, RouteCode = "DEFAULT", PathId = 1,
        OperationCode = OpCode, StageCode = Stage, StandardDuration = 60m, SetupTime = 0m
    };

    private static OperationResourceEligibility Elig(int materialId, int resourceId) => new()
    {
        MaterialId = materialId, ProductionDepartmentId = DeptId, RouteCode = "DEFAULT",
        OperationCode = OpCode, ResourceId = resourceId, Priority = 1, CapacityFactor = 1m
    };
}
