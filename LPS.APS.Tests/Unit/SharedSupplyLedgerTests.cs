using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// 0号位 v2.16 §3 两张验收夹具：共享供给按父件顺序消费，A=T1、B=T2。
/// </summary>
public sealed class SharedSupplyLedgerTests
{
    private static readonly DateTime Day = new(2026, 12, 7, 0, 0, 0);
    private static readonly DateTime T1 = Day.AddHours(10);
    private static readonly DateTime T2 = Day.AddHours(14);

    private static FinalTaskDraft Batch(string id, DateTime end, decimal qty, string? stageBatch = null, string source = "X", string stage = "S1")
        => new()
        {
            FinalDraftId = id,
            SourceDraftId = source,
            MaterialId = 100,
            FactoryId = 1,
            StageCode = stage,
            OperationCode = "OP10",
            Quantity = qty,
            PlannedProcessQty = qty,
            UOM = "PCS",
            PlannedStartTime = end.AddHours(-1),
            PlannedEndTime = end,
            Duration = 60m,
            ExecutionBatchDraftKey = stageBatch ?? id,
            StageExecutionBatchDraftKey = stageBatch ?? id
        };

    private static readonly IReadOnlyList<ParentNeed> AB = new[]
    {
        new ParentNeed("A", 60m, 0m),
        new ParentNeed("B", 40m, 0m)
    };

    [Fact]
    public void 夹具一_全PI_60T1加40T2_A得T1_B得T2()
    {
        var timeline = SharedSupplyLedger.BuildTimeline(
            nonTaskSupplies: null,
            childTasks: new[] { Batch("B1", T1, 60m), Batch("B2", T2, 40m) },
            planningStart: Day);

        Assert.True(SharedSupplyLedger.TryComputeReadyTimes(
            AB, timeline, out var ready, out var ledger, out var failures), string.Join(";", failures));

        Assert.Equal(T1, ready["A"]);
        Assert.Equal(T2, ready["B"]);

        // 台账逐值：T1 累计 60、A 齐套；T2 累计 100、B 齐套。
        Assert.Equal(new[] { 60m, 100m }, ledger.Select(r => r.CumulativeSupply).ToArray());
        Assert.Contains("A", ledger.Single(r => r.At == T1).ReadyParents);
        Assert.DoesNotContain("B", ledger.Single(r => r.At == T1).ReadyParents);
        Assert.Contains("B", ledger.Single(r => r.At == T2).ReadyParents);
    }

    [Fact]
    public void 夹具二_库存30加PI40T1加30T2_A得T1_B得T2_库存不双计()
    {
        var nonTask = new (decimal, DateTime?, string?, string)[]
        {
            (30m, null, "INVENTORY", "INV:1")
        };

        var timeline = SharedSupplyLedger.BuildTimeline(
            nonTaskSupplies: nonTask,
            childTasks: new[] { Batch("B1", T1, 40m), Batch("B2", T2, 30m) },
            planningStart: Day);

        Assert.True(SharedSupplyLedger.TryComputeReadyTimes(
            AB, timeline, out var ready, out var ledger, out var failures), string.Join(";", failures));

        Assert.Equal(T1, ready["A"]);     // 30 库存 + T1 的 30
        Assert.Equal(T2, ready["B"]);     // T1 剩余 10 + T2 的 30
        Assert.Equal(100m, ledger.Last().CumulativeSupply);   // 30 + 40 + 30，库存只计一次
    }

    [Fact]
    public void 父需100_等T2()
    {
        var timeline = SharedSupplyLedger.BuildTimeline(
            null, new[] { Batch("B1", T1, 60m), Batch("B2", T2, 40m) }, Day);

        Assert.True(SharedSupplyLedger.TryComputeReadyTimes(
            new[] { new ParentNeed("P100", 100m, 0m) },
            timeline, out var ready, out _, out _));
        Assert.Equal(T2, ready["P100"]);
    }

    [Fact]
    public void 时间未知的非库存供给_不入账()
    {
        var nonTask = new (decimal, DateTime?, string?, string)[]
        {
            (999m, null, "INTER_FACTORY_ORDER", "SH:X")
        };

        var timeline = SharedSupplyLedger.BuildTimeline(
            nonTask, new[] { Batch("B1", T1, 50m) }, Day);

        Assert.Single(timeline);
        Assert.Equal(50m, timeline[0].Qty);
    }

    [Fact]
    public void 同一物理批多道OP_只算一次()
    {
        var tasks = new[]
        {
            Batch("O1", T1, 100m, "SB1"),
            Batch("O2", T1.AddMinutes(10), 100m, "SB1"),
            Batch("O3", T1.AddMinutes(20), 100m, "SB1")
        };

        var timeline = SharedSupplyLedger.BuildTimeline(null, tasks, Day);
        Assert.Single(timeline);
        Assert.Equal(100m, timeline[0].Qty);
        Assert.Equal(T1.AddMinutes(20), timeline[0].At);
    }

    [Fact]
    public void P2口径_库存加PI_按父顺序_A得T1_B得T2()
    {
        var request = new DomainSolveRequest
        {
            PlanningStart = Day,
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                // DemandSequence = 业务父件顺序（逐父顺序消费的唯一依据，不是「谁先落定」）。
                new() { LogicalDemandKey = "C", DemandKey = "ORDER_C", AllocationSequence = 10, MaterialId = 100, DemandSequence = 10 },
                new() { LogicalDemandKey = "A", DemandKey = "ORDER_A", AllocationSequence = 11, MaterialId = 200, DemandSequence = 11 },
                new() { LogicalDemandKey = "B", DemandKey = "ORDER_B", AllocationSequence = 12, MaterialId = 200, DemandSequence = 12 }
            },
            AllocationLineage = new List<AllocationLineage>
            {
                new() { AllocationSequence = 10, DemandKey = "ORDER_C", SupplyType = "INVENTORY", Quantity = 30m, AvailableTime = null }
            }
        };

        var scheduled = new List<FinalTaskDraft>
        {
            Batch("B1", T1, 40m, source: "C"),
            Batch("B2", T2, 30m, source: "C")
        };
        var constraints = new ConstraintContext();
        constraints.CrossMaterialParentToChildren["A"] = new List<string> { "C" };
        constraints.CrossMaterialParentToChildren["B"] = new List<string> { "C" };
        constraints.CrossMaterialEdges[("A", "C")] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = "A", ChildKey = "C", RequiredQty = 60m, LagMinutes = 0m }
        };
        constraints.CrossMaterialEdges[("B", "C")] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = "B", ChildKey = "C", RequiredQty = 40m, LagMinutes = 0m }
        };

        var reported = new HashSet<string>(StringComparer.Ordinal);

        var floorA = Day;
        var pendingA = new Dictionary<string, decimal>(StringComparer.Ordinal);
        PhaseTwoInitialScheduler.TryApplySharedSupplyFloor(
            request, scheduled, "A", constraints, pendingA, reported, ref floorA);
        Assert.Equal(T1, floorA);
        Assert.Empty(reported);
        Assert.Equal(60m, pendingA["C"]);

        // 提交 A 的预留（生产里由真实落定后提交；总量账 + 逐父边提交账同写）。
        constraints.SharedSupplyConsumedQty["C"] = pendingA["C"];
        constraints.SharedSupplyCommittedByEdge[("A", "C")] = pendingA["C"];

        var floorB = Day;
        var pendingB = new Dictionary<string, decimal>(StringComparer.Ordinal);
        PhaseTwoInitialScheduler.TryApplySharedSupplyFloor(
            request, scheduled, "B", constraints, pendingB, reported, ref floorB);
        Assert.Equal(T2, floorB);     // 30 库存 + 40(T1) 已被 A 用到 60，B 要等累计 100
        Assert.Empty(reported);
        Assert.Equal(40m, pendingB["C"]);
    }

    [Fact]
    public void 区间分配_按FIFO归属到具体来源()
    {
        var nonTask = new (decimal, DateTime?, string?, string)[]
        {
            (30m, null, "INVENTORY", "INV:1")
        };
        var timeline = SharedSupplyLedger.BuildTimeline(
            nonTask, new[] { Batch("B1", T1, 40m), Batch("B2", T2, 30m) }, Day);

        // 取前 60：30 库存 + 10 来自 T1。
        var first = SharedSupplyLedger.AllocateRange(timeline, skipQty: 0m, takeQty: 60m);
        Assert.Equal(2, first.Count);
        Assert.Contains(first, r => r.SourceId == "INV:1" && r.Qty == 30m);
        Assert.Contains(first, r => r.Qty == 30m && r.SourceId.StartsWith("TASK:", StringComparison.Ordinal));

        // 跳过前 30 再取 50：T1 余 40 + T2 的 10 ⇒ 必须跨两个来源。
        var second = SharedSupplyLedger.AllocateRange(timeline, skipQty: 30m, takeQty: 50m);
        Assert.Equal(2, second.Count);
        Assert.Equal(50m, second.Sum(r => r.Qty));
    }

    // ── Q11 负例：60.2 / 61 边界 —— 必须等下一事件，不得按「够 60 就算齐」放行 ──
    [Fact]
    public void 必要量60点2_不放行于60_等到100()
    {
        var timeline = SharedSupplyLedger.BuildTimeline(
            null, new[] { Batch("B1", T1, 60m), Batch("B2", T2, 40m) }, Day);

        Assert.True(SharedSupplyLedger.TryComputeReadyTimes(
            new[] { new ParentNeed("P602", 60.2m, 0m) },
            timeline, out var ready, out _, out _));
        Assert.Equal(T2, ready["P602"]);

        Assert.True(SharedSupplyLedger.TryComputeReadyTimes(
            new[] { new ParentNeed("P61", 61m, 0m) },
            timeline, out var ready61, out _, out _));
        Assert.Equal(T2, ready61["P61"]);

        // 边界自检：恰好 60 ⇒ T1（不是 T2）。
        Assert.True(SharedSupplyLedger.TryComputeReadyTimes(
            new[] { new ParentNeed("P60", 60m, 0m) },
            timeline, out var ready60, out _, out _));
        Assert.Equal(T1, ready60["P60"]);
    }

    // ── Q11 负例：可信 30 + 时间未知 999 —— 只认 30，不得把未知量当可用 ──
    [Fact]
    public void 混合可信与未知_未知量不抬齐套()
    {
        var nonTask = new (decimal, DateTime?, string?, string)[]
        {
            (30m, null, "INVENTORY", "INV:1"),
            (999m, null, "INTER_FACTORY_ORDER", "SH:UNKNOWN")
        };
        var timeline = SharedSupplyLedger.BuildTimeline(nonTask, null, Day);

        Assert.Single(timeline);
        Assert.Equal(30m, timeline[0].Qty);

        Assert.False(SharedSupplyLedger.TryComputeReadyTimes(
            new[] { new ParentNeed("P", 40m, 0m) },
            timeline, out _, out _, out var failures));
        Assert.Contains(failures, f => f.Contains("K06_SHARED_SUPPLY_UNREACHED(30/40)"));
    }

    // ── Q11 负例：合法独立供给（无对应 Allocation 归属）不得算进该子件 ──
    [Fact]
    public void 别的DemandKey的Allocation_不算给本子件()
    {
        var request = new DomainSolveRequest
        {
            PlanningStart = Day,
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new() { LogicalDemandKey = "C", DemandKey = "ORDER_C", AllocationSequence = 10, MaterialId = 100 },
                new() { LogicalDemandKey = "OTHER", DemandKey = "ORDER_OTHER", AllocationSequence = 20, MaterialId = 100 }
            },
            AllocationLineage = new List<AllocationLineage>
            {
                // 属于 OTHER 的库存，不得被 C 消费。
                new() { AllocationSequence = 20, DemandKey = "ORDER_OTHER", SupplyType = "INVENTORY", Quantity = 500m, AvailableTime = null }
            }
        };

        var timeline = SharedSupplyLedger.BuildTimelineForDemand(request, null, "C");
        Assert.Empty(timeline);
    }

    // ── Q11 正例：SH 链**带可信时间** ⇒ 按该时点入账（与「时间未知不入账」区分）──
    [Fact]
    public void SH链带可信时间_按该时点入账()
    {
        var request = new DomainSolveRequest
        {
            PlanningStart = Day,
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new() { LogicalDemandKey = "C", DemandKey = "ORDER_C", AllocationSequence = 10, MaterialId = 100 }
            },
            AllocationLineage = new List<AllocationLineage>
            {
                new() { AllocationSequence = 11, DemandKey = "ORDER_C", SupplyType = "INTER_FACTORY_ORDER", Quantity = 60m, AvailableTime = T1 }
            }
        };

        var timeline = SharedSupplyLedger.BuildTimelineForDemand(request, null, "C");
        Assert.Single(timeline);
        Assert.Equal(T1, timeline[0].At);
        Assert.Equal(60m, timeline[0].Qty);
    }

    // ── 多 Stage：只取必要 Stage 的批，避免同一物理批跨 Stage 重复发放 ──
    [Fact]
    public void 多Stage_只取必要Stage的批()
    {
        var s1 = Batch("S1A", T1, 60m, source: "C", stage: "S1");
        var s2 = Batch("S2A", T2, 40m, source: "C", stage: "S2");

        var request = new DomainSolveRequest
        {
            PlanningStart = Day,
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new() { LogicalDemandKey = "C", DemandKey = "ORDER_C", AllocationSequence = 10, MaterialId = 100, RequiredStageCode = "S1" }
            }
        };

        var timeline = SharedSupplyLedger.BuildTimelineForDemand(request, new[] { s1, s2 }, "C");
        Assert.Single(timeline);
        Assert.Equal(60m, timeline[0].Qty);
    }

    // ── 夹具四：50 + 50 两批，两父各 50 ⇒ 按顺序 A=T1、B=T2 ──
    [Fact]
    public void 夹具四_50加50_A得T1_B得T2()
    {
        var timeline = SharedSupplyLedger.BuildTimeline(
            null, new[] { Batch("B1", T1, 50m), Batch("B2", T2, 50m) }, Day);

        Assert.True(SharedSupplyLedger.TryComputeReadyTimes(
            new[] { new ParentNeed("A", 50m, 0m), new ParentNeed("B", 50m, 0m) },
            timeline, out var ready, out _, out _));
        Assert.Equal(T1, ready["A"]);
        Assert.Equal(T2, ready["B"]);
    }

    // ── 多 Slice：同批库存分多段（各自时点），累计到阈值才齐套 ──
    [Fact]
    public void 多Slice库存_按各自时点累计()
    {
        var nonTask = new (decimal, DateTime?, string?, string)[]
        {
            (20m, T1, "INVENTORY", "INV:1"),
            (20m, T2, "INVENTORY", "INV:2")
        };
        var timeline = SharedSupplyLedger.BuildTimeline(nonTask, null, Day);

        // 20 < 30 ⇒ 要等第二段；恰好 20 ⇒ 第一段即可。
        Assert.True(SharedSupplyLedger.TryComputeReadyTimes(
            new[] { new ParentNeed("P20", 20m, 0m) },
            timeline, out var ready20, out _, out _));
        Assert.Equal(T1, ready20["P20"]);

        Assert.True(SharedSupplyLedger.TryComputeReadyTimes(
            new[] { new ParentNeed("P30", 30m, 0m) },
            timeline, out var ready30, out _, out _));
        Assert.Equal(T2, ready30["P30"]);

        Assert.True(SharedSupplyLedger.TryComputeReadyTimes(
            new[] { new ParentNeed("P35", 35m, 0m) },
            timeline, out var ready35, out _, out _));
        Assert.Equal(T2, ready35["P35"]);
    }

    // ── SH 整单 100：一次性供给，父件要 100 才齐套；100.1 不得放行 ──
    [Fact]
    public void SH整单100_整单齐套_超出不放行()
    {
        var timeline = SharedSupplyLedger.BuildTimeline(
            new (decimal, DateTime?, string?, string)[] { (100m, T1, "INTER_FACTORY_ORDER", "SH:O1") },
            null, Day);

        Assert.True(SharedSupplyLedger.TryComputeReadyTimes(
            new[] { new ParentNeed("P100", 100m, 0m) },
            timeline, out var ready, out _, out _));
        Assert.Equal(T1, ready["P100"]);

        Assert.False(SharedSupplyLedger.TryComputeReadyTimes(
            new[] { new ParentNeed("P100.1", 100.1m, 0m) },
            timeline, out _, out _, out var failures));
        Assert.Contains(failures, f => f.Contains("UNREACHED(100/100.1)"));
    }

    // ── 仅 LT：齐套时点 = 供给达到阈值时点 + 边适用 LT（加一次，不按数量乘）──
    [Fact]
    public void 边适用LT_在齐套时点加一次()
    {
        var timeline = SharedSupplyLedger.BuildTimeline(null, new[] { Batch("B1", T1, 60m) }, Day);

        Assert.True(SharedSupplyLedger.TryComputeReadyTimes(
            new[] { new ParentNeed("P", 60m, 120m) },
            timeline, out var ready, out _, out _));
        Assert.Equal(T1.AddMinutes(120), ready["P"]);
    }

    // ── 断链：子件既无 Allocation 归属、也没有已落批 ⇒ 明确不可达，不静默通过 ──
    [Fact]
    public void 断链_无供给来源_明确不可达()
    {
        var request = new DomainSolveRequest
        {
            PlanningStart = Day,
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new() { LogicalDemandKey = "C", DemandKey = "ORDER_C", AllocationSequence = 10, MaterialId = 100 }
            },
            AllocationLineage = new List<AllocationLineage>()
        };

        var timeline = SharedSupplyLedger.BuildTimelineForDemand(request, null, "C");
        Assert.Empty(timeline);

        Assert.False(SharedSupplyLedger.TryComputeReadyTimes(
            new[] { new ParentNeed("P", 10m, 0m) },
            timeline, out _, out _, out var failures));
        Assert.Contains(failures, f => f.Contains("UNREACHED(0/10)"));
    }

    [Fact]
    public void 供给不足_返回失败并给出已累计量()
    {
        var timeline = SharedSupplyLedger.BuildTimeline(
            null, new[] { Batch("B1", T1, 50m) }, Day);

        Assert.False(SharedSupplyLedger.TryComputeReadyTimes(
            new[] { new ParentNeed("A", 60m, 0m) },
            timeline, out _, out _, out var failures));
        Assert.Contains(failures, f => f.Contains("K06_SHARED_SUPPLY_UNREACHED(50/60)"));
    }

    /// <summary>
    /// 0号位 v2.19 §5（RulePriority/P-003）：来源顺序按**序号数值**，不按字符串。
    /// `LINEAGE:10` 字典序在 `LINEAGE:2` 之前；若按字符串排序会把第 10 笔提前扣掉。
    /// </summary>
    [Fact]
    public void 来源顺序_按序号数值_不按字符串()
    {
        var timeline = SharedSupplyLedger.BuildTimeline(
            new (decimal, DateTime?, string?, string)[]
            {
                (10m, null, "INVENTORY", "LINEAGE:10"),
                (10m, null, "INVENTORY", "LINEAGE:2")
            },
            null,
            Day);

        Assert.Equal(2, timeline.Count);
        Assert.Equal("LINEAGE:2", timeline[0].SourceId);
        Assert.Equal("LINEAGE:10", timeline[1].SourceId);
    }
}
