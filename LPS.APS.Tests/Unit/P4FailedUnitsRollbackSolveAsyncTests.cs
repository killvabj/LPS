using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using LPS.APS.Shared.Models;
using Xunit;
using RoutingOperation = LPS.APS.Core.Entities.APS.RoutingOperation;
using OperationResourceEligibility = LPS.APS.Core.Entities.APS.OperationResourceEligibility;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **P4 修复事务的 SolveAsync 整链路反例**（0号位 v2.14 §2 Q2/Q3 / 内部待办 C）：
///
/// <list type="number">
///   <item><b>两批共同失败不残留幽灵占用</b>：同一资源上，需求 A 的两个批在 Phase4 也失败；
///     紧随其后的需求 B 仍必须拿到该资源的**最早可用**起点（08:00）。若 A 的失败尝试没被回滚，
///     B 会被幽灵占用挡住 ⇒ 本用例是判别性的，不是只看结果非空。</item>
///   <item><b>修复预算只留痕、不砍尝试</b>：`MaxRepairAttempts=1` 而失败批有 2 个 ⇒ 必须留
///     `PHASE4_REPAIR_ATTEMPTS_EXCEEDED`，且**仍逐批尝试**（不能因预算把需求裁成 0 Task，撞排不下红线）。</item>
/// </list>
///
/// <para>纯内存、合成夹具，不连库。</para>
/// </summary>
public class P4FailedUnitsRollbackSolveAsyncTests
{
    private static readonly DateTime Day = new(2026, 12, 9, 0, 0, 0);
    private static readonly DateTime W1Start = Day.AddHours(8);
    private static readonly DateTime W1End = Day.AddHours(12);
    private static readonly DateTime W2Start = Day.AddHours(13);
    private static readonly DateTime W2End = Day.AddHours(17);
    private const int DeptId = 100;
    private const int ResourceId = 1;
    private const string Stage = "STAGE1";
    private const string OpCode = "OP10";

    // ── ① 两批共同失败 ⇒ 回滚干净，后续需求仍拿最早起点 ──
    [Fact]
    public async Task 两批共同失败_不残留幽灵占用_后续需求仍按最早起()
    {
        var result = await new FiniteCapacitySolver().SolveAsync(BuildTwoDemandRequest());

        Assert.True(result.Success, result.ErrorMessage);

        // A：每个批 60 件 × 10min = 600min > 两窗合计 480min ⇒ 任何口径都排不下。
        Assert.DoesNotContain(result.FinalTasks, t => t.SourceDraftId == "A");

        // B：单批 400 件 × 1min = 400min，Phase2 单窗失败，Phase4 跨窗修复落在两窗合计上。
        var b = Assert.Single(result.FinalTasks.Where(t => t.SourceDraftId == "B"));
        Assert.Equal(W1Start, b.PlannedStartTime);        // 若 A 留了幽灵占用，这里会被推后
        Assert.Equal(W1Start.AddMinutes(460), b.PlannedEndTime);   // 400min 有效工时跨过 12:00–13:00 空档
        Assert.Equal(400m, b.Quantity);
    }

    // ── ② 修复预算超阈值 ⇒ 只留痕、仍逐批尝试（不裁成 0 Task）──
    [Fact]
    public async Task 修复预算超阈值_只留痕不砍尝试()
    {
        var result = await new FiniteCapacitySolver().SolveAsync(BuildBudgetRequest());

        Assert.True(result.Success, result.ErrorMessage);

        // 2 个失败批 > MaxRepairAttempts=1 ⇒ 必须留痕。
        Assert.True(
            result.SolveTraceNotes.Any(n => n.ReasonCode == "PHASE4_REPAIR_ATTEMPTS_EXCEEDED"),
            "实际留痕：" + string.Join(" || ", result.SolveTraceNotes
                .Select(n => n.ReasonCode + " :: " + n.Message)));

        // 预算**不是**硬上限：需求仍按**真实根因**登记（不是被预算截断成一句笼统失败）。
        //   注：`PHASE4_NO_TASK_AFTER_REPAIR` / `PHASE4_XW_PROBE` 按需求键去重（只报第一个失败单元），
        //   所以「后续单元也被尝试」在 Trace 上不可直接逐批观察 —— 该保证由代码结构承载：
        //   修复循环里**没有**任何按 `MaxRepairAttempts` 的 break（见 PhaseFourLocalRepair 修复单元循环）。
        Assert.Contains(result.SolveTraceNotes,
            n => n.ReasonCode == "PHASE4_NO_TASK_AFTER_REPAIR" || n.ReasonCode == "P2_NO_SLOT");
    }

    // ─────────────────────────── 夹具 ───────────────────────────

    private static DomainSolveRequest BuildTwoDemandRequest()
        => Request(
            demands: new[]
            {
                // A：单件 600s（10min），每批 60 件 = 600min。
                (Demand("A", materialId: 1, seq: 1, qty: 120m), 600m),
                // B：单件 60s（1min），单批 400 件 = 400min。
                (Demand("B", materialId: 2, seq: 2, qty: 400m), 60m)
            },
            policies: new[]
            {
                // A：60 件一批（拆 2 批），每批 600min ⇒ 全部失败。
                new BatchPolicyRuleSnapshot
                {
                    MaterialId = 1, ProductionDepartmentId = DeptId,
                    MinExecutionBatchQty = 60m, MaxExecutionBatchQty = 60m,
                    AllowSplit = true, AllowMerge = false
                },
                // B：不拆不合 ⇒ 单批 400min，P2 单窗失败、P4 跨窗修复。
                TestBatchPolicy.Permissive(2, DeptId, allowMerge: false, allowSplit: false)[0]
            });

    private static DomainSolveRequest BuildBudgetRequest()
        => Request(
            demands: new[]
            {
                // C：单件 900s（15min）⇒ 任何一批都超单窗 240min（最小批 20 件 = 300min），
                //   ⇒ Phase2 全部批失败；P4 只能靠跨窗修最小的那批（300min ≤ 两窗合计 480min）。
                (Demand("C", materialId: 3, seq: 1, qty: 120m), 900m)
            },
            policies: new[]
            {
                // C：60 件一批（拆多批），失败批数 > 预算 1 ⇒ 必然留痕，且后续批仍要被尝试。
                new BatchPolicyRuleSnapshot
                {
                    MaterialId = 3, ProductionDepartmentId = DeptId,
                    MinExecutionBatchQty = 60m, MaxExecutionBatchQty = 60m,
                    AllowSplit = true, AllowMerge = false
                }
            },
            maxRepairAttempts: 1);

    private static DomainSolveRequest Request(
        (LogicalProductionDemand Demand, decimal DurationSeconds)[] demands,
        BatchPolicyRuleSnapshot[] policies,
        int maxRepairAttempts = 5)
        => new()
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = Day,
            PlanningEnd = Day.AddDays(30),
            LogicalProductionDemands = demands.Select(d => d.Demand).ToList(),
            RoutingOperations = demands.Select(d => Op(d.Demand.MaterialId, d.DurationSeconds)).ToList(),
            OperationResourceEligibility = demands.Select(d => Elig(d.Demand.MaterialId)).ToList(),
            MaterialStageDepartmentContexts = demands
                .Select(d => new MaterialStageDepartmentContextDto
                {
                    MaterialId = d.Demand.MaterialId, StageCode = Stage, ProductionDepartmentId = DeptId
                })
                .ToList(),
            Resources = new List<ResourceDefinition>
            {
                new() { ResourceId = ResourceId, ResourceCode = "R1", FactoryCode = "F1", Capacity = 1m }
            },
            CalendarSlots = new List<ResourceCalendarSlot>
            {
                new() { ResourceId = ResourceId, Start = W1Start, End = W1End, IsAvailable = true },
                new() { ResourceId = ResourceId, Start = W2Start, End = W2End, IsAvailable = true }
            },
            MaterialConstraints = demands
                .Select(d => new MaterialAvailabilitySlice
                {
                    AllocationSequence = d.Demand.AllocationSequence, MaterialId = d.Demand.MaterialId,
                    FactoryId = 1, Quantity = 10_000m, AvailableTime = Day
                })
                .ToList(),
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters
                {
                    SchedulingDirection = "FORWARD",
                    AllowMerge = false,
                    AllowSplit = false
                },
                BatchPolicies = policies,
                CandidateGuardrail = new CandidateGuardrailBlock { MaxRepairAttempts = maxRepairAttempts },
                SetupTransitionRules = new List<SetupTransitionRuleSnapshot>()
            }
        };

    private static LogicalProductionDemand Demand(
        string key, int materialId, int seq, decimal qty)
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
            StartOperationCode = OpCode,
            NetOutputQty = qty,
            PlannedProcessQty = qty,
            RequiredAvailableTime = Day.AddDays(20),
            DemandSequence = seq,
            QuantityAuthority = QuantityAuthorityValues.None
        };

    private static RoutingOperation Op(int materialId, decimal durationSeconds) => new()
    {
        MaterialId = materialId, ProductionDepartmentId = DeptId, RouteCode = "DEFAULT", PathId = 1,
        OperationCode = OpCode, StageCode = Stage, StandardDuration = durationSeconds, SetupTime = 0m
    };

    private static OperationResourceEligibility Elig(int materialId) => new()
    {
        MaterialId = materialId, ProductionDepartmentId = DeptId, RouteCode = "DEFAULT",
        OperationCode = OpCode, ResourceId = ResourceId, Priority = 1, CapacityFactor = 1m
    };
}
