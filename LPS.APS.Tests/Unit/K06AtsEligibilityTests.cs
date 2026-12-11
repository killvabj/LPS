using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **G4 补强：真实 ATS / 独立无 Allocation 资格核**（0号位 v1.5 附件E §2 G4「立刻完成」）。
///
/// <para>判据来自 `K06BatchLedger`（0号位 v2.9 §3.2 / v2.13 §5.2 / v2.15 §3）：</para>
/// <list type="number">
///   <item><b>有分配行（AllocationLineage）但 Task 无份额</b> ⇒ 拒 `K06_ATS_MISSING`，**不得**按 Task 整量发放；</item>
///   <item><b>合法独立需求（无分配行）</b> ⇒ 按 Task 整量一条事件，这是其自身份额证据，不要求 ATS；</item>
///   <item><b>有分配行且有份额</b> ⇒ 按**份额**发放，不得按 Task 整量。</item>
/// </list>
///
/// <para>判别力：三条需求同夹具并列，只改「有无分配行 / 有无份额」，期望三条结果各不相同；
/// 若实现退化为「一律按 Task 整量」或「一律要求 ATS」，必有断言失败。</para>
/// </summary>
public class K06AtsEligibilityTests
{
    private static readonly DateTime Day = new(2026, 12, 1);

    private const int MaterialId = 7;
    private const string Stage = "CN_MACH";

    private static readonly string TaskA = Guid.NewGuid().ToString();
    private static readonly string TaskB = Guid.NewGuid().ToString();
    private static readonly string TaskC = Guid.NewGuid().ToString();

    [Fact]
    public void ATS三态_有行无份额拒_无行整量发_有行有份额按份额发()
    {
        var request = new DomainSolveRequest
        {
            PlanVersionId = 1,
            DomainKey = "TEST",
            PlanningStart = Day,
            PlanningEnd = Day.AddDays(10),
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                Demand("A", allocationSequence: 10, qty: 10m),   // 有分配行、无份额
                Demand("B", allocationSequence: 0, qty: 7m),     // 合法独立需求
                Demand("C", allocationSequence: 20, qty: 10m)    // 有分配行、有份额 5
            },
            AllocationLineage = new List<AllocationLineage>
            {
                Lineage(10, "A"),
                Lineage(20, "C")
            }
        };

        var tasks = new List<FinalTaskDraft>
        {
            Task(TaskA, "A", qty: 10m, batchKey: "EB|A|001"),
            Task(TaskB, "B", qty: 7m, batchKey: "EB|B|001"),
            Task(TaskC, "C", qty: 10m, batchKey: "EB|C|001")
        };

        var shares = new List<AllocationTaskShare>
        {
            new() { FinalDraftId = TaskC, AllocationSequence = 20, ComponentQty = 5m }
        };

        var (events, rejections) = K06BatchLedger.BuildQuantityTimeEvents(tasks, shares, request);

        // ① 有分配行、无份额 ⇒ 拒 K06_ATS_MISSING，且**不产事件**（不得按 Task 整量顶替）。
        var rejectionA = Assert.Single(rejections, r => r.FinalDraftId == TaskA);
        Assert.Equal(K06QuantityEventRejectReasons.AtsMissing, rejectionA.Reason);
        Assert.DoesNotContain(events, e => e.FinalDraftId == TaskA);

        // ② 合法独立需求（无分配行）⇒ 按 Task 整量一条事件，本需求不产生拒绝。
        var eventB = Assert.Single(events, e => e.FinalDraftId == TaskB);
        Assert.Equal(7m, eventB.Qty);
        Assert.Equal(K06QuantityEventKind.NormalPi, eventB.Kind);
        Assert.Null(eventB.AllocationSequence);   // 无份额 ⇒ 无分配序号
        Assert.DoesNotContain(rejections, r => r.FinalDraftId == TaskB);

        // ③ 有分配行、有份额 ⇒ 按份额 5 发放，不得按 Task 整量 10。
        var eventC = Assert.Single(events, e => e.FinalDraftId == TaskC);
        Assert.Equal(5m, eventC.Qty);
        Assert.Equal(20L, eventC.AllocationSequence);
        Assert.DoesNotContain(rejections, r => r.FinalDraftId == TaskC);
    }

    // ════════════════════════════════════════════════════════════════════

    private static LogicalProductionDemand Demand(string key, long allocationSequence, decimal qty)
        => new()
        {
            LogicalDemandKey = key,
            PlanVersionId = 1,
            DomainKey = "TEST",
            AllocationSequence = allocationSequence,
            DemandKey = key,
            OrderId = 1,
            MaterialId = MaterialId,
            FactoryId = 1,
            NetOutputQty = qty,
            PlannedProcessQty = qty,
            RequiredAvailableTime = Day.AddDays(5),
            DemandSequence = 1
        };

    private static AllocationLineage Lineage(long seq, string demandKey)
        => new()
        {
            AllocationSequence = seq,
            DemandKey = demandKey,
            MaterialId = MaterialId,
            SupplyType = "NORMAL_PI",
            SupplyKey = "SK" + seq,
            Quantity = 10m,
            AvailableTime = Day
        };

    private static FinalTaskDraft Task(string id, string source, decimal qty, string batchKey)
        => new()
        {
            FinalDraftId = id,
            SourceDraftId = source,
            MaterialId = MaterialId,
            FactoryId = 1,
            StageCode = Stage,
            OperationCode = "J101",
            OperationSeq = 1,
            ResourceId = 1,
            Quantity = qty,
            PlannedProcessQty = qty,
            UOM = "PCS",
            PlannedStartTime = Day,
            PlannedEndTime = Day.AddHours(1),
            ExecutionBatchDraftKey = batchKey
        };
}
