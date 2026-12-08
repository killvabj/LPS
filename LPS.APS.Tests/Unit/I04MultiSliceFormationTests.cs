using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using LPS.APS.Shared.Models;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **I-04：多 Slice × PI 合法自由量 × 累计消费 × 超限不截断 × A/B 原执行身份**（v1.31 I-04）。
///
/// <para>走**生产入口** <see cref="PhaseTwoInitialScheduler.FormExecutionBatches"/>：
/// 同一 PI / 物料 / Stage 的两个 Slice 依次出批，`PiStageCommitLedger` 逐笔累计；
/// 恰满边界合法；第三条超限必须 **fail-closed 且不静默截断**；A/B 既存执行批不消费 PI 账、身份不变。</para>
/// <para>纯内存，不连库。</para>
/// </summary>
public class I04MultiSliceFormationTests
{
    private const int MaterialId = 1;
    private const int FactoryId = 1;
    private const int Dept = 100;
    private const string PiNo = "PI-MULTI";
    private const string Stage = "STAGE1";
    private static readonly DateTime Day = new(2026, 12, 1);

    private static LogicalProductionDemand Demand(
        string key, long seq, decimal qty, DateTime required, bool ab = false)
        => new()
        {
            LogicalDemandKey = key,
            ProductionInstructionNo = PiNo,
            PlanVersionId = 1L,
            DomainKey = "DOMAIN",
            AllocationSequence = seq,
            DemandKey = key,
            MaterialId = MaterialId,
            FactoryId = FactoryId,
            StartStageCode = Stage,
            NetOutputQty = qty,
            PlannedProcessQty = qty,
            RequiredAvailableTime = required,
            DemandSequence = (int)seq,
            IsContinuation = ab,
            NoSplitMerge = ab
        };

    private static BatchPolicyRuleSnapshot Policy(decimal? max = null)
        => new()
        {
            MaterialId = MaterialId,
            ProductionDepartmentId = Dept,
            MinExecutionBatchQty = null,
            MaxExecutionBatchQty = max,
            AllowSplit = true,
            AllowMerge = false
        };

    private static PiRemainingFact Fact()
        => new()
        {
            ProductionInstructionNo = PiNo,
            MaterialId = MaterialId,
            FactoryId = FactoryId,
            OrderType = "",
            PiQuantity = 100m,
            PiReceivedQty = 0m,
            PiRemainingQty = 100m
        };

    private static PhaseTwoInitialScheduler.PiStageQuantityContext Ctx(decimal stageFree = 100m, decimal committed = 0m)
        => new(PiNo, MaterialId, Stage, stageFree, committed);

    // ── ① 多 Slice：40 + 60 恰满 100 ⇒ 两批都合法，第三条 10 超限且不截断 ──
    [Fact]
    public void 多Slice累计消费_四十加六十恰满_第三条超限不截断()
    {
        var ledger = new PhaseTwoInitialScheduler.PiStageCommitLedger();

        var f1 = PhaseTwoInitialScheduler.FormExecutionBatches(
            Demand("S1", 1, 40m, Day), Policy(), new[] { Fact() }, Ctx(), ledger);
        Assert.True(f1.IsLegal, f1.ConflictReason);
        Assert.Equal(40m, Assert.Single(f1.Batches).NetOutputQty);
        Assert.Equal(40m, ledger.Committed(PiNo, MaterialId, Stage));

        var f2 = PhaseTwoInitialScheduler.FormExecutionBatches(
            Demand("S2", 2, 60m, Day.AddDays(1)), Policy(), new[] { Fact() }, Ctx(), ledger);
        Assert.True(f2.IsLegal, f2.ConflictReason);
        Assert.Equal(60m, Assert.Single(f2.Batches).NetOutputQty);
        Assert.Equal(100m, ledger.Committed(PiNo, MaterialId, Stage));   // 恰满边界合法

        var f3 = PhaseTwoInitialScheduler.FormExecutionBatches(
            Demand("S3", 3, 10m, Day.AddDays(2)), Policy(), new[] { Fact() }, Ctx(), ledger);
        Assert.False(f3.IsLegal);
        Assert.Empty(f3.Batches);                                        // 不得静默截断成可用量
        Assert.Equal(100m, ledger.Committed(PiNo, MaterialId, Stage));   // 失败不扣账
    }

    // ── ② 同一 Slice 重试（候选失败后重算）：账本不变，仍按同一自由量判 ──
    [Fact]
    public void 同一Slice重试_账本不被失败污染()
    {
        var ledger = new PhaseTwoInitialScheduler.PiStageCommitLedger();
        var demand = Demand("S1", 1, 90m, Day);

        var overCtx = Ctx(stageFree: 50m);   // 90 > 50 ⇒ 失败
        var failed = PhaseTwoInitialScheduler.FormExecutionBatches(
            demand, Policy(), new[] { Fact() }, overCtx, ledger);
        Assert.False(failed.IsLegal);
        Assert.Equal(0m, ledger.Committed(PiNo, MaterialId, Stage));

        var okCtx = Ctx(stageFree: 100m);    // 90 ≤ 100 ⇒ 合法
        var ok = PhaseTwoInitialScheduler.FormExecutionBatches(
            demand, Policy(), new[] { Fact() }, okCtx, ledger);
        Assert.True(ok.IsLegal, ok.ConflictReason);
        Assert.Equal(90m, Assert.Single(ok.Batches).NetOutputQty);
        Assert.Equal(90m, ledger.Committed(PiNo, MaterialId, Stage));
    }

    // ── ③ A/B 既存执行批：身份与数量不变，且不消费 PI 账 ──
    [Fact]
    public void AB既存执行批_身份数量不变且不消费PI账()
    {
        var ledger = new PhaseTwoInitialScheduler.PiStageCommitLedger();

        // 配置 Max=10 < 连续量 30；StageFree=10 —— 若误入 PI 门禁会被判越限。
        var formation = PhaseTwoInitialScheduler.FormExecutionBatches(
            Demand("AB-1", 1, 30m, Day, ab: true),
            Policy(max: 10m),
            new[] { Fact() },
            Ctx(stageFree: 10m),
            ledger);

        Assert.True(formation.IsLegal, formation.ConflictReason);
        Assert.Equal(30m, Assert.Single(formation.Batches).NetOutputQty);  // 原执行身份/数量
        Assert.Equal(0m, ledger.Committed(PiNo, MaterialId, Stage));       // A/B 不新增 C 桶批，不扣 PI 账
    }
}
