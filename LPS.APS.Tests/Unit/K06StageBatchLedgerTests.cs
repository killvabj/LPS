using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using LPS.APS.Shared.Models;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **K06 Stage 物理批账本（v2.8 §4 增量）**：
/// Stage 物理批键、数量-时间事件（普通 PI / SH 区分）、版本化写集、异常回滚。
///
/// <para>全部为隔离原型验证：账本**不接入**生产主循环，只由本文件驱动。</para>
/// </summary>
public class K06StageBatchLedgerTests
{
    private static readonly DateTime Work0 = new(2026, 12, 1, 8, 0, 0);
    private static readonly DateTime Work1 = new(2026, 12, 1, 17, 0, 0);

    private static FinalTaskDraft Task(
        string id, string demand, int material, int resource,
        DateTime start, DateTime end,
        string? execBatch = null, string? stageBatch = null,
        decimal qty = 1m, string stage = "S1", string op = "M101", int priority = 0)
        => new()
        {
            FinalDraftId = id,
            SourceDraftId = demand,
            MaterialId = material,
            FactoryId = 1,
            StageCode = stage,
            OperationCode = op,
            ResourceId = resource,
            RouteCode = "R",
            PathId = 1,
            Quantity = qty,
            PlannedProcessQty = qty,
            UOM = "PS",
            PlannedStartTime = start,
            PlannedEndTime = end,
            SetupTime = 0m,
            IsCriticalPath = true,
            Priority = priority,
            Duration = (decimal)(end - start).TotalMinutes,
            EffectiveProcessMinutes = (decimal)(end - start).TotalMinutes,
            ExecutionBatchDraftKey = execBatch,
            StageExecutionBatchDraftKey = stageBatch
        };

    // ── ① 物理批键：优先 StageExecutionBatchDraftKey，缺失才回落 ──
    [Fact]
    public void 物理批成员_优先Stage键_缺失才回落执行键()
    {
        var tasks = new List<FinalTaskDraft>
        {
            Task("A1", "dA", 10, 900, Work0, Work0.AddHours(1), execBatch: "EB1", stageBatch: "SB1"),
            Task("A2", "dA", 10, 901, Work0, Work0.AddHours(1), execBatch: "EB1", stageBatch: "SB1"),
            Task("B1", "dB", 11, 900, Work0.AddHours(1), Work0.AddHours(2), execBatch: "EB2"),
            Task("C1", "dC", 12, 901, Work0.AddHours(2), Work0.AddHours(3))
        };

        var members = K06BatchLedger.BuildStageBatchMembers(tasks);

        Assert.Equal(new[] { 0, 1 }, members["SB1"].ToArray());
        Assert.Equal(new[] { 2 }, members["EB2"].ToArray());       // 回落执行键
        Assert.False(members.ContainsKey("EB1"));                   // 有 Stage 键时不再按执行键分组
        Assert.Equal(2, members.Count);                             // 无任何批键的 C1 不入索引
    }

    // ── ② 数量-时间事件：按份额展开，数量取 ComponentQty ──
    [Fact]
    public void 数量时间事件_按份额展开_数量取份额量()
    {
        var tasks = new List<FinalTaskDraft>
        {
            Task("T1", "d1", 10, 900, Work0, Work0.AddHours(1), qty: 100m)
        };
        var shares = new List<AllocationTaskShare>
        {
            new() { FinalDraftId = "T1", AllocationSequence = 1, ComponentQty = 60m },
            new() { FinalDraftId = "T1", AllocationSequence = 2, ComponentQty = 40m }
        };
        var request = new DomainSolveRequest
        {
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new() { LogicalDemandKey = "d1", MaterialId = 10, NetOutputQty = 100m }
            },
            AllocationLineage = new List<AllocationLineage>
            {
                new() { AllocationSequence = 1, DemandKey = "d1", SupplyType = "PRODUCTION_INSTRUCTION" },
                new() { AllocationSequence = 2, DemandKey = "d1", SupplyType = "PRODUCTION_INSTRUCTION" }
            }
        };

        var (events, rejections) = K06BatchLedger.BuildQuantityTimeEvents(tasks, shares, request);

        Assert.Empty(rejections);
        Assert.Equal(2, events.Count);
        Assert.Equal(new[] { 60m, 40m }, events.Select(e => e.Qty).ToArray());
        Assert.Equal(new long?[] { 1, 2 }, events.Select(e => e.AllocationSequence).ToArray());
        Assert.All(events, e => Assert.Equal(Work0.AddHours(1), e.At));
        Assert.All(events, e => Assert.Equal(K06QuantityEventKind.NormalPi, e.Kind));
    }

    // ── ③ 合法独立需求（无分配行、无份额）⇒ 按 Task 整量一条 ──
    [Fact]
    public void 数量时间事件_无分配行的独立需求按整量一条()
    {
        var tasks = new List<FinalTaskDraft>
        {
            Task("T1", "d1", 10, 900, Work0, Work0.AddHours(1), qty: 75m)
        };

        var request = new DomainSolveRequest
        {
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new()
                {
                    LogicalDemandKey = "d1", MaterialId = 10,
                    NetOutputQty = 75m, PlannedProcessQty = 75m
                }
            }
        };

        var (events, rejections) = K06BatchLedger.BuildQuantityTimeEvents(
            tasks, Array.Empty<AllocationTaskShare>(), request);

        Assert.Empty(rejections);
        var e = Assert.Single(events);
        Assert.Equal(75m, e.Qty);
        Assert.Null(e.AllocationSequence);
        Assert.Equal(K06QuantityEventKind.NormalPi, e.Kind);
    }

    // ── ③b 无分配行但需求键不在 LPD 域 ⇒ 身份未知，不按整量发放（v2.13 §5.2）──
    [Fact]
    public void 无分配行但需求键不在LPD_拒绝不发放()
    {
        var tasks = new List<FinalTaskDraft>
        {
            Task("T1", "GHOST", 10, 900, Work0, Work0.AddHours(1), qty: 75m)
        };
        var request = new DomainSolveRequest
        {
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new() { LogicalDemandKey = "d1", MaterialId = 10, NetOutputQty = 75m }
            }
        };

        var (events, rejections) = K06BatchLedger.BuildQuantityTimeEvents(
            tasks, Array.Empty<AllocationTaskShare>(), request);

        Assert.Empty(events);
        var rejection = Assert.Single(rejections);
        Assert.Equal(K06QuantityEventRejectReasons.DemandIdentityUnknown, rejection.Reason);
        Assert.Equal("GHOST", rejection.DemandKey);
    }

    // ── ③c 份额归属的需求键不在 LPD 域 ⇒ 身份未知，不发放 ──
    [Fact]
    public void 份额归属需求键不在LPD_拒绝不发放()
    {
        var tasks = new List<FinalTaskDraft>
        {
            Task("T1", "d1", 10, 900, Work0, Work0.AddHours(1), qty: 100m)
        };
        var shares = new List<AllocationTaskShare>
        {
            new() { FinalDraftId = "T1", AllocationSequence = 1, ComponentQty = 60m }
        };
        var request = new DomainSolveRequest
        {
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new() { LogicalDemandKey = "d1", MaterialId = 10, NetOutputQty = 100m }
            },
            AllocationLineage = new List<AllocationLineage>
            {
                // 份额序号存在，但归属键 GHOST 不是本 Run 的真实 LPD。
                new() { AllocationSequence = 1, DemandKey = "GHOST", SupplyType = "PRODUCTION_INSTRUCTION" }
            }
        };

        var (events, rejections) = K06BatchLedger.BuildQuantityTimeEvents(tasks, shares, request);

        Assert.Empty(events);
        Assert.Equal(K06QuantityEventRejectReasons.DemandIdentityUnknown,
            Assert.Single(rejections).Reason);
    }

    // ── ③d 键域：LDK（`PlanVersion_AllocationSeq`）≠ `AllocationLineage.DemandKey`（原始需求键）──
    //   生产事实（PeggingOrchestrator.cs:20375 / :21417）。旧夹具把两者写成同一字符串，掩盖了比较恒不命中的缺陷。
    [Fact]
    public void 合批份额_LDK与原始需求键不同域_按LPD桥归属()
    {
        var tasks = new List<FinalTaskDraft>
        {
            Task("T1", "999539_101", 10, 900, Work0, Work0.AddHours(1), qty: 100m)
        };
        var shares = new List<AllocationTaskShare>
        {
            new() { FinalDraftId = "T1", AllocationSequence = 101, ComponentQty = 60m },
            new() { FinalDraftId = "T1", AllocationSequence = 102, ComponentQty = 40m }
        };
        var request = new DomainSolveRequest
        {
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new() { LogicalDemandKey = "999539_101", DemandKey = "ORDER_11_X_6", AllocationSequence = 101, NetOutputQty = 60m },
                new() { LogicalDemandKey = "999539_102", DemandKey = "ORDER_11_X_6", AllocationSequence = 102, NetOutputQty = 40m }
            },
            AllocationLineage = new List<AllocationLineage>
            {
                new() { AllocationSequence = 101, DemandKey = "ORDER_11_X_6", SupplyType = "PRODUCTION_INSTRUCTION", Quantity = 60m },
                new() { AllocationSequence = 102, DemandKey = "ORDER_11_X_6", SupplyType = "PRODUCTION_INSTRUCTION", Quantity = 40m }
            }
        };

        var (events, rejections) = K06BatchLedger.BuildQuantityTimeEvents(tasks, shares, request);

        Assert.Empty(rejections);
        Assert.Equal(2, events.Count);
        Assert.Equal(60m, events.Single(e => e.DemandKey == "999539_101").Qty);
        Assert.Equal(40m, events.Single(e => e.DemandKey == "999539_102").Qty);
    }

    // ── ③e 合批需求有分配行但缺 ATS：必须按 **LDK** 认出「有分配行」 ──
    //   修复前 `demandHasLineage` 存原始键、Task 键是 LDK ⇒ 永不命中 ⇒ 整量 100 当独立需求发放（fail-OPEN）。
    [Fact]
    public void 合批需求有分配行但缺ATS_按LDK识别_不当作独立需求发放()
    {
        var tasks = new List<FinalTaskDraft>
        {
            Task("T1", "999539_101", 10, 900, Work0, Work0.AddHours(1), qty: 100m)
        };
        var request = new DomainSolveRequest
        {
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new() { LogicalDemandKey = "999539_101", DemandKey = "ORDER_11_X_6", AllocationSequence = 101, NetOutputQty = 100m }
            },
            AllocationLineage = new List<AllocationLineage>
            {
                new() { AllocationSequence = 101, DemandKey = "ORDER_11_X_6", SupplyType = "PRODUCTION_INSTRUCTION", Quantity = 100m }
            }
        };

        var (events, rejections) = K06BatchLedger.BuildQuantityTimeEvents(
            tasks, Array.Empty<AllocationTaskShare>(), request);

        Assert.Empty(events);
        Assert.Equal(K06QuantityEventRejectReasons.AtsMissing, Assert.Single(rejections).Reason);
    }

    // ── ③f 同序号对应多个 LPD ⇒ 归属歧义，拒绝不发放 ──
    [Fact]
    public void 同序号多LPD_归属歧义_拒绝不发放()
    {
        var tasks = new List<FinalTaskDraft>
        {
            Task("T1", "999539_101", 10, 900, Work0, Work0.AddHours(1), qty: 50m)
        };
        var shares = new List<AllocationTaskShare>
        {
            new() { FinalDraftId = "T1", AllocationSequence = 101, ComponentQty = 50m }
        };
        var request = new DomainSolveRequest
        {
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new() { LogicalDemandKey = "999539_101", DemandKey = "ORDER_11_X_6", AllocationSequence = 101, NetOutputQty = 50m },
                new() { LogicalDemandKey = "999540_101", DemandKey = "ORDER_11_X_6", AllocationSequence = 101, NetOutputQty = 50m }
            },
            AllocationLineage = new List<AllocationLineage>
            {
                new() { AllocationSequence = 101, DemandKey = "ORDER_11_X_6", SupplyType = "PRODUCTION_INSTRUCTION", Quantity = 50m }
            }
        };

        var (events, rejections) = K06BatchLedger.BuildQuantityTimeEvents(tasks, shares, request);

        Assert.Empty(events);
        Assert.Equal(K06QuantityEventRejectReasons.DemandIdentityUnknown, Assert.Single(rejections).Reason);
    }

    // ── ④ 有分配行但缺 ATS ⇒ **不得**按整 Task 量顶替，登记 K06_ATS_MISSING ──
    [Fact]
    public void 有分配行但缺ATS_不产事件且登记拒绝()
    {
        var tasks = new List<FinalTaskDraft>
        {
            Task("T1", "d1", 10, 900, Work0, Work0.AddHours(1), qty: 100m)
        };
        var request = new DomainSolveRequest
        {
            AllocationLineage = new List<AllocationLineage>
            {
                new() { AllocationSequence = 1, DemandKey = "d1", SupplyType = "PRODUCTION_INSTRUCTION" }
            }
        };

        var (events, rejections) = K06BatchLedger.BuildQuantityTimeEvents(
            tasks, Array.Empty<AllocationTaskShare>(), request);

        Assert.Empty(events);                     // ← 不得把 100 全部给出去
        var rej = Assert.Single(rejections);
        Assert.Equal(K06QuantityEventRejectReasons.AtsMissing, rej.Reason);
        Assert.Equal("d1", rej.DemandKey);
    }

    // ── ⑤ 供给身份来自 SupplyType：INTER_FACTORY_ORDER ⇒ Sh；其它 ⇒ NormalPi ──
    [Fact]
    public void 数量时间事件_按SupplyType区分普通PI与SH()
    {
        var tasks = new List<FinalTaskDraft>
        {
            Task("T1", "d1", 10, 900, Work0, Work0.AddHours(1), qty: 10m),
            Task("T2", "d2", 20, 901, Work0.AddHours(1), Work0.AddHours(2), qty: 20m)
        };
        var shares = new List<AllocationTaskShare>
        {
            new() { FinalDraftId = "T1", AllocationSequence = 1, ComponentQty = 10m },
            new() { FinalDraftId = "T2", AllocationSequence = 2, ComponentQty = 20m }
        };
        var request = new DomainSolveRequest
        {
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new() { LogicalDemandKey = "d1", MaterialId = 10, NetOutputQty = 10m },
                new() { LogicalDemandKey = "d2", MaterialId = 20, NetOutputQty = 20m }
            },
            // TimeBasis 刻意设成 SH_LINKED：**不得**据此判 SH（v2.9 §3）
            MaterialConstraints = new List<MaterialAvailabilitySlice>
            {
                new() { MaterialId = 20, TimeBasis = "SH_LINKED" }
            },
            AllocationLineage = new List<AllocationLineage>
            {
                new() { AllocationSequence = 1, DemandKey = "d1", SupplyType = "PRODUCTION_INSTRUCTION" },
                // v1.31 K06-4：SH 身份必须带真实 SupplyKey，否则 fail-closed（见 ⑲/新增用例）。
                new() { AllocationSequence = 2, DemandKey = "d2", SupplyType = "INTER_FACTORY_ORDER", SupplyKey = "SH-2" }
            }
        };

        var (events, rejections) = K06BatchLedger.BuildQuantityTimeEvents(tasks, shares, request);

        Assert.Empty(rejections);
        Assert.Equal(K06QuantityEventKind.NormalPi, events.Single(e => e.DemandKey == "d1").Kind);
        Assert.Equal(K06QuantityEventKind.Sh, events.Single(e => e.DemandKey == "d2").Kind);
    }

    // ── ⑥ 同一批三道 OP：按 (批,需求,Stage,分配) 去重，60/40 不放大成 300 ──
    [Fact]
    public void 同一批多道OP_数量不重复发放()
    {
        var tasks = new List<FinalTaskDraft>
        {
            Task("A1", "dA", 10, 900, Work0, Work0.AddHours(1), execBatch: "B1", stage: "S1", qty: 100m),
            Task("A2", "dA", 10, 901, Work0.AddHours(1), Work0.AddHours(2), execBatch: "B1", stage: "S1", qty: 100m),
            Task("A3", "dA", 10, 902, Work0.AddHours(2), Work0.AddHours(3), execBatch: "B1", stage: "S1", qty: 100m),
            Task("B1", "dB", 10, 900, Work0, Work0.AddHours(1), execBatch: "B1", stage: "S1", qty: 100m)
        };
        var shares = new List<AllocationTaskShare>
        {
            new() { FinalDraftId = "A1", AllocationSequence = 1, ComponentQty = 60m },
            new() { FinalDraftId = "A2", AllocationSequence = 1, ComponentQty = 60m },
            new() { FinalDraftId = "A3", AllocationSequence = 1, ComponentQty = 60m },
            new() { FinalDraftId = "B1", AllocationSequence = 2, ComponentQty = 40m }
        };
        var request = new DomainSolveRequest
        {
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new() { LogicalDemandKey = "dA", MaterialId = 10, NetOutputQty = 60m },
                new() { LogicalDemandKey = "dB", MaterialId = 10, NetOutputQty = 40m }
            },
            AllocationLineage = new List<AllocationLineage>
            {
                new() { AllocationSequence = 1, DemandKey = "dA", SupplyType = "PRODUCTION_INSTRUCTION" },
                new() { AllocationSequence = 2, DemandKey = "dB", SupplyType = "PRODUCTION_INSTRUCTION" }
            }
        };

        var (events, rejections) = K06BatchLedger.BuildQuantityTimeEvents(tasks, shares, request);

        Assert.Empty(rejections);
        Assert.Equal(2, events.Count);                       // 不是 4 条
        Assert.Equal(60m, events.Single(e => e.DemandKey == "dA").Qty);   // 不是 180
        Assert.Equal(40m, events.Single(e => e.DemandKey == "dB").Qty);
        // 取该需求该 Stage 的**最晚**完成时点
        Assert.Equal(Work0.AddHours(3), events.Single(e => e.DemandKey == "dA").At);
    }

    // ── ⑦ 分配行 SupplyType 为空 ⇒ 供给身份未知，拒绝而不猜 ──
    [Fact]
    public void 供给身份为空_拒绝而不猜()
    {
        var tasks = new List<FinalTaskDraft>
        {
            Task("T1", "d1", 10, 900, Work0, Work0.AddHours(1), qty: 10m)
        };
        var shares = new List<AllocationTaskShare>
        {
            new() { FinalDraftId = "T1", AllocationSequence = 1, ComponentQty = 10m }
        };
        var request = new DomainSolveRequest
        {
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new() { LogicalDemandKey = "d1", MaterialId = 10, NetOutputQty = 10m }
            },
            AllocationLineage = new List<AllocationLineage>
            {
                new() { AllocationSequence = 1, DemandKey = "d1", SupplyType = "" }
            }
        };

        var (events, rejections) = K06BatchLedger.BuildQuantityTimeEvents(tasks, shares, request);

        Assert.Empty(events);
        Assert.Equal(K06QuantityEventRejectReasons.SupplyIdentityUnknown,
            Assert.Single(rejections).Reason);
    }

    // ── ⑤ 版本冲突 ⇒ 拒绝且一处不改 ──
    [Fact]
    public void 版本冲突_拒绝且不改()
    {
        var tasks = TwoLayerTasks();
        var before = Snapshot(tasks);
        var ledger = new K06BatchLedger();   // 版本 0

        // 带一个错误版本提交
        var ok = ledger.TryApply(tasks, Request(), Ctx(), "B1", Work0.AddHours(2),
            expectedVersion: 5, out var refusal);

        Assert.False(ok);
        Assert.Contains("K06_VERSION_CONFLICT", refusal);
        Assert.Equal(before, Snapshot(tasks));
        Assert.Equal(0, ledger.Version);
        Assert.Null(ledger.LastWriteSet);
    }

    // ── ⑥ 成功提交 ⇒ 版本 +1，写集记录改动下标 ──
    [Fact]
    public void 成功提交_版本递增且写集记录改动()
    {
        var tasks = TwoLayerTasks();
        var ledger = new K06BatchLedger();

        var ok = ledger.TryApply(tasks, Request(), Ctx(), "B1", Work0.AddHours(2),
            expectedVersion: 0, out var refusal);

        Assert.True(ok, refusal);
        Assert.Equal(1, ledger.Version);
        Assert.NotNull(ledger.LastWriteSet);
        Assert.Equal(1, ledger.LastWriteSet!.Version);
        Assert.NotEmpty(ledger.LastWriteSet.ChangedIndices);

        // 写集的「改后」必须与任务表现状一致
        foreach (var i in ledger.LastWriteSet.ChangedIndices)
        {
            Assert.Equal(tasks[i].PlannedStartTime, ledger.LastWriteSet.After[i].Start);
            Assert.Equal(tasks[i].PlannedEndTime, ledger.LastWriteSet.After[i].End);
        }

        // 第二次提交必须用新版本
        var stale = ledger.TryApply(tasks, Request(), Ctx(), "B1", Work0.AddHours(3),
            expectedVersion: 0, out var staleRefusal);
        Assert.False(stale);
        Assert.Contains("K06_VERSION_CONFLICT", staleRefusal);
    }

    // ── ⑧ 全状态快照：同输入两次摘要一致 ──
    [Fact]
    public void 全状态快照_同输入两次摘要一致()
    {
        var tasks = TwoLayerTasks();
        var request = new DomainSolveRequest();

        var a = K06BatchLedger.CaptureState(tasks, null, request);
        var b = K06BatchLedger.CaptureState(tasks, null, request);

        Assert.Equal(a.Digest, b.Digest);
        Assert.Equal(2, a.Tasks.Count);
        Assert.False(string.IsNullOrEmpty(a.Digest));
    }

    // ── ⑨ 带状态提交：写集记录摘要、变动身份与事件增删 ──
    [Fact]
    public void 带状态提交_写集记录摘要与事件增删()
    {
        var tasks = TwoLayerTasks();
        var ledger = new K06BatchLedger();

        var ok = ledger.TryApplyWithState(
            tasks, Request(), Ctx(), "B1", Work0.AddHours(2),
            expectedVersion: 0, shares: null, out var refusal);

        Assert.True(ok, refusal);
        Assert.NotNull(ledger.LastWriteSet);
        var ws = ledger.LastWriteSet!;
        Assert.Equal(1, ws.Version);
        Assert.NotEqual(ws.BeforeDigest, ws.AfterDigest);
        Assert.Contains("D1", ws.ChangedTaskIds);
        // 任务后移 ⇒ 事件时点变化：至少一条新增 + 一条消失
        Assert.NotEmpty(ws.AddedEventKeys);
        Assert.NotEmpty(ws.RemovedEventKeys);
    }

    // ── ⑩ 增量 vs 重建：一致时通过，篡改占用后被识破 ──
    [Fact]
    public void 增量与重建比对_能识破占用不一致()
    {
        var beforeTasks = TwoLayerTasks();
        var afterTasks = TwoLayerTasks();
        var request = new DomainSolveRequest();

        var before = K06BatchLedger.CaptureState(beforeTasks, null, request);

        // 把 D1 后移 2h，得到一致的新状态
        afterTasks[0] = Task("D1", "demand_D", 101, 900,
            Work0.AddHours(2), Work0.AddHours(3), execBatch: "B1", stage: "S1");
        var consistent = K06BatchLedger.CaptureState(afterTasks, null, request);

        Assert.True(K06BatchLedger.OccupancyMatchesRebuild(before, consistent));

        // 篡改：占用删掉一条 ⇒ 增量视图与重建对不上
        var tampered = new K06StateSnapshot
        {
            Tasks = consistent.Tasks,
            Events = consistent.Events,
            Occupancy = new Dictionary<int, IReadOnlyList<(DateTime, DateTime)>>(),
            Digest = consistent.Digest
        };

        Assert.False(K06BatchLedger.OccupancyMatchesRebuild(before, tampered));
    }

    // ── ⑪ Setup 邻接重算：按「上一产品 → 本产品」规则回写 Setup ──
    [Fact]
    public void Setup邻接重算_按前产品规则回写()
    {
        var tasks = new List<FinalTaskDraft>
        {
            Task("X", "dX", 10, 900, Work0, Work0.AddHours(1), execBatch: "BX", stage: "S1"),
            Task("D", "dD", 20, 900, Work0.AddHours(1).AddMinutes(30), Work0.AddHours(2).AddMinutes(30),
                execBatch: "BD", stage: "S1")
        };

        var ctxx = CtxWithSetup(fromMaterial: 10, toMaterial: 20, setupMinutes: 30m);

        var ok = K06BatchLedger.RecomputeSetupAdjacency(tasks, ctxx, out var violation);

        Assert.True(ok, violation);
        Assert.Equal(30m, tasks.Single(t => t.FinalDraftId == "D").SetupTime);
        Assert.Equal(0m, tasks.Single(t => t.FinalDraftId == "X").SetupTime);   // 无前产品 ⇒ 不评价
    }

    // ── ⑫ Setup 变大后压到前任务 ⇒ 邻接违例 ──
    [Fact]
    public void Setup邻接重算_压到前任务即违例()
    {
        var tasks = new List<FinalTaskDraft>
        {
            Task("X", "dX", 10, 900, Work0, Work0.AddHours(1), execBatch: "BX", stage: "S1"),
            // 起点紧贴前任务结束：Setup 30 分钟会压进前任务
            Task("D", "dD", 20, 900, Work0.AddHours(1), Work0.AddHours(2), execBatch: "BD", stage: "S1")
        };

        var ctxx = CtxWithSetup(fromMaterial: 10, toMaterial: 20, setupMinutes: 30m);

        var ok = K06BatchLedger.RecomputeSetupAdjacency(tasks, ctxx, out var violation);

        Assert.False(ok);
        Assert.Contains("K06_SETUP_ADJACENCY_VIOLATION", violation);
        Assert.Equal(30m, tasks.Single(t => t.FinalDraftId == "D").SetupTime);
    }

    private static ConstraintContext CtxWithSetup(int fromMaterial, int toMaterial, decimal setupMinutes)
    {
        var c = new ConstraintContext();
        c.DepartmentByMaterialStage[(fromMaterial, "S1")] = 100;
        c.DepartmentByMaterialStage[(toMaterial, "S1")] = 100;
        c.SetupExactRules[new SetupOptimizer.SetupExactKey(100, "S1", "M101", 900, fromMaterial, toMaterial)]
            = setupMinutes;
        return c;
    }

    // ── ⑬ 被拦需求恢复 P4 前基线：只动被拦需求 ──
    [Fact]
    public void 被拦需求恢复基线_只动被拦需求()
    {
        var d1Old = Task("D1", "d1", 101, 900, Work0, Work0.AddHours(1), stage: "S1");
        var d2 = Task("D2", "d2", 102, 901, Work0, Work0.AddHours(1), stage: "S1");
        var d1Moved = Task("D1", "d1", 101, 900, Work0.AddHours(3), Work0.AddHours(4), stage: "S1");

        var scheduled = new List<FinalTaskDraft> { d1Moved, d2 };   // P4 把 d1 移走了
        var preP4 = new List<FinalTaskDraft> { d1Old, d2 };
        var repaired = new List<FinalTaskDraft>
        {
            Task("R1", "d1", 101, 900, Work0.AddHours(5), Work0.AddHours(6), stage: "S1"),
            Task("R2", "d3", 103, 901, Work0.AddHours(6), Work0.AddHours(7), stage: "S1")
        };

        K06BatchLedger.RestoreDemandBaseline(scheduled, preP4, repaired, new[] { "d1" });

        // d1 恢复为 P4 前对象；d2 原样保留
        Assert.Same(d1Old, scheduled.Single(t => t.SourceDraftId == "d1"));
        Assert.Same(d2, scheduled.Single(t => t.SourceDraftId == "d2"));
        // 只删 d1 的修复任务，d3 的保留
        Assert.DoesNotContain(repaired, t => t.SourceDraftId == "d1");
        Assert.Contains(repaired, t => t.SourceDraftId == "d3");
    }

    // ── ⑭ SH 整单：同一 SH 键的份额合并到**最后完成时点**，量不按段拆分 ──
    [Fact]
    public void SH整单_合并到最后完成时点()
    {
        var tasks = new List<FinalTaskDraft>
        {
            Task("S1", "d1", 20, 900, Work0, Work0.AddHours(1), qty: 40m, stage: "S1"),
            Task("S2", "d1", 20, 901, Work0.AddHours(2), Work0.AddHours(3), qty: 60m, stage: "S1")
        };
        var shares = new List<AllocationTaskShare>
        {
            new() { FinalDraftId = "S1", AllocationSequence = 1, ComponentQty = 40m },
            new() { FinalDraftId = "S2", AllocationSequence = 2, ComponentQty = 60m }
        };
        var request = new DomainSolveRequest
        {
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new() { LogicalDemandKey = "d1", MaterialId = 20, NetOutputQty = 100m }
            },
            AllocationLineage = new List<AllocationLineage>
            {
                new() { AllocationSequence = 1, DemandKey = "d1", SupplyType = "INTER_FACTORY_ORDER", SupplyKey = "SH-1" },
                new() { AllocationSequence = 2, DemandKey = "d1", SupplyType = "INTER_FACTORY_ORDER", SupplyKey = "SH-1" }
            }
        };

        var (events, rejections) = K06BatchLedger.BuildQuantityTimeEvents(tasks, shares, request);

        Assert.Empty(rejections);
        var e = Assert.Single(events);                 // 整单一条，不是 40+60 两段
        Assert.Equal(100m, e.Qty);
        Assert.Equal(Work0.AddHours(3), e.At);         // 等最后必要完成
        Assert.Equal(K06QuantityEventKind.Sh, e.Kind);
    }

    // ── ⑮ 外域固定块进占用：重建与增量都包含该块 ──
    [Fact]
    public void 外域固定块_进入占用且对账一致()
    {
        var tasks = new List<FinalTaskDraft>
        {
            Task("T1", "d1", 10, 900, Work0, Work0.AddHours(1), stage: "S1")
        };
        var ctx = new ConstraintContext();
        ctx.ResourceBlocks[900] = new List<ResourceBlockInfo>
        {
            new() { ResourceId = 900, StartTime = Work0.AddHours(2), EndTime = Work0.AddHours(4), Reason = "OTHER_DOMAIN" }
        };

        var before = K06BatchLedger.CaptureState(tasks, null, new DomainSolveRequest(), ctx);
        var after = K06BatchLedger.CaptureState(tasks, null, new DomainSolveRequest(), ctx);

        // 占用量：任务 1 段 + 外域块 1 段
        Assert.Equal(2, before.Occupancy[900].Count);
        Assert.Contains((Work0.AddHours(2), Work0.AddHours(4)), before.Occupancy[900]);
        Assert.True(K06BatchLedger.OccupancyMatchesRebuild(before, after, ctx));
    }

    // ── ⑯ 取消：事务未开始即拒绝，任务与版本不变 ──
    [Fact]
    public void 取消_事务不开始且不留痕迹()
    {
        var tasks = TwoLayerTasks();
        var before = Snapshot(tasks);
        var ledger = new K06BatchLedger();
        using var cts = new System.Threading.CancellationTokenSource();
        cts.Cancel();

        var ok = ledger.TryApplyWithState(
            tasks, Request(), Ctx(), "B1", Work0.AddHours(2),
            expectedVersion: 0, shares: null, out var refusal, cts.Token);

        Assert.False(ok);
        Assert.Contains("K06_CANCELLED", refusal);
        Assert.Equal(before, Snapshot(tasks));
        Assert.Equal(0, ledger.Version);
        Assert.Null(ledger.LastWriteSet);
    }

    // ── ⑰ 份额身份按**份额自己的** AllocationSequence 反查，不按 Task 锚点需求归错 ──
    [Fact]
    public void 份额身份_按份额序号反查_不按Task锚点需求()
    {
        var tasks = new List<FinalTaskDraft>
        {
            Task("T1", "A", 10, 900, Work0, Work0.AddHours(1), qty: 100m)
        };
        var shares = new List<AllocationTaskShare>
        {
            new() { FinalDraftId = "T1", AllocationSequence = 1, ComponentQty = 60m },
            new() { FinalDraftId = "T1", AllocationSequence = 2, ComponentQty = 40m }
        };
        var request = new DomainSolveRequest
        {
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new() { LogicalDemandKey = "A", MaterialId = 10, NetOutputQty = 60m },
                new() { LogicalDemandKey = "B", MaterialId = 10, NetOutputQty = 40m }
            },
            AllocationLineage = new List<AllocationLineage>
            {
                new() { AllocationSequence = 1, DemandKey = "A", SupplyType = "PRODUCTION_INSTRUCTION" },
                new() { AllocationSequence = 2, DemandKey = "B", SupplyType = "PRODUCTION_INSTRUCTION" }
            }
        };

        var (events, rejections) = K06BatchLedger.BuildQuantityTimeEvents(tasks, shares, request);

        Assert.Empty(rejections);
        Assert.Equal(2, events.Count);
        // 旧实现把两条都写成 Task.SourceDraftId=A；正确结果必须按份额序号归 A/B。
        Assert.Equal(60m, events.Single(e => e.DemandKey == "A").Qty);
        Assert.Equal(40m, events.Single(e => e.DemandKey == "B").Qty);
    }

    // ── ⑱ 份额序号查不到 ⇒ fail-closed：不回落 Task 需求、不填 0 ──
    [Fact]
    public void 份额序号不可证_拒绝且不回落Task需求()
    {
        var tasks = new List<FinalTaskDraft>
        {
            Task("T1", "A", 10, 900, Work0, Work0.AddHours(1), qty: 100m)
        };
        var shares = new List<AllocationTaskShare>
        {
            new() { FinalDraftId = "T1", AllocationSequence = 99, ComponentQty = 100m }
        };
        var request = new DomainSolveRequest
        {
            AllocationLineage = new List<AllocationLineage>
            {
                new() { AllocationSequence = 1, DemandKey = "A", SupplyType = "PRODUCTION_INSTRUCTION" }
            }
        };

        var (events, rejections) = K06BatchLedger.BuildQuantityTimeEvents(tasks, shares, request);

        Assert.Empty(events);
        var rejection = Assert.Single(rejections);
        Assert.Equal(K06QuantityEventRejectReasons.ShareIdentityUnknown, rejection.Reason);
        Assert.Equal("A", rejection.DemandKey);
    }

    // ── ⑲ 同一 SH 键跨两个必要 Stage：各一条 100，不跨 Stage 合成 200 ──
    [Fact]
    public void SH整单_两个必要Stage各一条_不跨Stage合成()
    {
        var tasks = new List<FinalTaskDraft>
        {
            Task("T1", "d1", 20, 900, Work0, Work0.AddHours(1), qty: 100m, stage: "S1"),
            Task("T2", "d1", 20, 901, Work0.AddHours(2), Work0.AddHours(3), qty: 100m, stage: "S2")
        };
        var shares = new List<AllocationTaskShare>
        {
            new() { FinalDraftId = "T1", AllocationSequence = 1, ComponentQty = 100m },
            new() { FinalDraftId = "T2", AllocationSequence = 2, ComponentQty = 100m }
        };
        var request = new DomainSolveRequest
        {
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new() { LogicalDemandKey = "d1", MaterialId = 20, NetOutputQty = 100m }
            },
            AllocationLineage = new List<AllocationLineage>
            {
                new() { AllocationSequence = 1, DemandKey = "d1", SupplyType = "INTER_FACTORY_ORDER", SupplyKey = "SH-1" },
                new() { AllocationSequence = 2, DemandKey = "d1", SupplyType = "INTER_FACTORY_ORDER", SupplyKey = "SH-1" }
            }
        };

        var (events, rejections) = K06BatchLedger.BuildQuantityTimeEvents(tasks, shares, request);

        Assert.Empty(rejections);
        Assert.Equal(2, events.Count);                          // 不是一条 200
        Assert.Equal(100m, events.Single(e => e.StageCode == "S1").Qty);
        Assert.Equal(100m, events.Single(e => e.StageCode == "S2").Qty);
        Assert.Equal(Work0.AddHours(1), events.Single(e => e.StageCode == "S1").At);
        Assert.Equal(Work0.AddHours(3), events.Single(e => e.StageCode == "S2").At);
    }

    // ── ⑲b SH 身份无真实 SupplyKey ⇒ fail-closed，不得原样留存 ──
    [Fact]
    public void SH身份无Key_拒绝而不原样留存()
    {
        var tasks = new List<FinalTaskDraft>
        {
            Task("T1", "d1", 20, 900, Work0, Work0.AddHours(1), qty: 100m, stage: "S1")
        };
        var shares = new List<AllocationTaskShare>
        {
            new() { FinalDraftId = "T1", AllocationSequence = 1, ComponentQty = 100m }
        };
        var request = new DomainSolveRequest
        {
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new() { LogicalDemandKey = "d1", MaterialId = 20, NetOutputQty = 100m }
            },
            AllocationLineage = new List<AllocationLineage>
            {
                new() { AllocationSequence = 1, DemandKey = "d1", SupplyType = "INTER_FACTORY_ORDER", SupplyKey = "" }
            }
        };

        var (events, rejections) = K06BatchLedger.BuildQuantityTimeEvents(tasks, shares, request);

        Assert.Empty(events);
        Assert.Equal(K06QuantityEventRejectReasons.ShKeyMissing, Assert.Single(rejections).Reason);
    }

    // ── ⑳ 失败提交：完整基线对象原样恢复，版本与上一份合法写集不变 ──
    [Fact]
    public void 失败提交_恢复完整基线对象_版本与写集不变()
    {
        var tasks = new List<FinalTaskDraft>
        {
            Task("A1", "dA", 10, 900, Work0, Work0.AddHours(1), execBatch: "B1", qty: 10m, priority: 7),
            Task("A2", "dB", 11, 901, Work0, Work0.AddHours(1), execBatch: "B1", qty: 10m, priority: 8)
        };
        var ctx = new ConstraintContext();
        ctx.ResourceCalendars[900] = new List<TimeWindow> { new(Work0, Work0.AddHours(10)) };
        ctx.ResourceCalendars[901] = new List<TimeWindow> { new(Work0, Work0.AddHours(2)) };
        var ledger = new K06BatchLedger();

        // 第一次：原地重排可成功（两台资源都能装下 0–1h）。
        var first = ledger.TryApplyWithState(
            tasks, Request(), ctx, "B1", Work0, expectedVersion: 0, shares: null, out var firstRefusal);
        Assert.True(first, firstRefusal);
        Assert.Equal(1, ledger.Version);

        var afterFirst = tasks.ToList();
        var writeSetAfterFirst = ledger.LastWriteSet;
        Assert.NotNull(writeSetAfterFirst);

        // 第二次：A1 能移到 2h，A2 的资源窗只有 0–1h ⇒ 找不到合法槽，整次撤销。
        var second = ledger.TryApplyWithState(
            tasks, Request(), ctx, "B1", Work0.AddHours(2), expectedVersion: 1, shares: null, out var secondRefusal);
        Assert.False(second);
        Assert.Contains("K06_NO_LEGAL_SLOT", secondRefusal);

        // ① 任务表回到第一次提交后的**同一批对象**（完整字段，不只时间）
        Assert.Equal(afterFirst.Count, tasks.Count);
        for (var i = 0; i < tasks.Count; i++) Assert.Same(afterFirst[i], tasks[i]);
        Assert.Equal(7, tasks[0].Priority);
        Assert.Equal(8, tasks[1].Priority);
        Assert.Equal(0m, tasks[0].SetupTime);

        // ② 版本不递增，上一份合法写集不被清空
        Assert.Equal(1, ledger.Version);
        Assert.Same(writeSetAfterFirst, ledger.LastWriteSet);
        Assert.Equal(1, ledger.LastWriteSet!.Version);
    }

    // ─────────────────────────── 夹具 ───────────────────────────

    private static List<FinalTaskDraft> TwoLayerTasks()
        => new()
        {
            Task("D1", "demand_D", 101, 900, Work0, Work0.AddHours(1), execBatch: "B1", stage: "S1"),
            Task("P1", "demand_P1", 201, 901, Work0.AddHours(1), Work0.AddHours(2), execBatch: "B2", stage: "S2")
        };

    private static DomainSolveRequest Request() => new()
    {
        PlanningEnd = new DateTime(2027, 1, 1),
        LogicalProductionDemands = new List<LogicalProductionDemand>
        {
            new() { LogicalDemandKey = "demand_D", MaterialId = 101, NetOutputQty = 1m },
            new() { LogicalDemandKey = "demand_P1", MaterialId = 201, NetOutputQty = 1m }
        }
    };

    private static ConstraintContext Ctx()
    {
        var c = new ConstraintContext();
        c.CrossMaterialParentToChildren["demand_P1"] = new List<string> { "demand_D" };
        foreach (var r in new[] { 900, 901 })
        {
            c.ResourceCalendars[r] = new List<TimeWindow> { new(Work0, Work1) };
        }
        return c;
    }

    private static List<(DateTime, DateTime)> Snapshot(IReadOnlyList<FinalTaskDraft> tasks)
        => tasks.Select(t => (t.PlannedStartTime, t.PlannedEndTime)).ToList();
}
