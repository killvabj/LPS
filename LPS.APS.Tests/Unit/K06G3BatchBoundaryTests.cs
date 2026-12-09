using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **G3 人工反例：批边界（0号位 v2.30 §G3 / v1.15 `:1311` / `:1320`）**。
///
/// <para>原文口径：`MinExecutionBatchQty` / `MaxExecutionBatchQty` / `PreferredBatchQty`
/// 「在V1统一解释为**经济软参数**」；合法 C 桶（含**合法无 PI 来源**）取 `Q_C` 出软 Preferred 批。
/// ⇒ **`Q_C < Min` 不是硬拒绝**：Min 只在经济偏离里记账，不得把合法需求判成冲突/缺配。</para>
///
/// <para>本组只钉边界，不改任何生产判定；纯内存、不连库。</para>
/// </summary>
public sealed class K06G3BatchBoundaryTests
{
    private const int MaterialId = 700001;
    private const int DeptId = 900;
    private const string Stage = "STAGE1";

    private static LogicalProductionDemand Demand(decimal netQty) => new()
    {
        LogicalDemandKey = "D1",
        PlanVersionId = 1L,
        DomainKey = "DOMAIN",
        AllocationSequence = 1,
        DemandKey = "D1",
        MaterialId = MaterialId,
        FactoryId = 1,
        StartStageCode = Stage,
        NetOutputQty = netQty,
        PlannedProcessQty = netQty,
        DemandSequence = 1
    };

    private static BatchPolicyRuleSnapshot Policy(decimal? min, decimal? max, bool allowSplit = false)
        => new()
        {
            MaterialId = MaterialId,
            ProductionDepartmentId = DeptId,
            MinExecutionBatchQty = min,
            MaxExecutionBatchQty = max,
            AllowSplit = allowSplit,
            AllowMerge = false
        };

    /// <summary>
    /// `Q_C = 6 < Min = 10`：仍是**合法**成批，且批净量保持 `Q_C` 原值。
    /// 反证性：若把 Min 当硬下限，本用例会 `IsLegal=false` 或 0 批。
    /// </summary>
    [Fact]
    public void Q_C小于Min_仍成批_不硬拒()
    {
        var formation = PhaseTwoInitialScheduler.FormExecutionBatches(
            Demand(6m), Policy(min: 10m, max: 20m));

        Assert.True(formation.IsLegal, formation.ConflictReason);
        Assert.False(formation.IsMissingPolicy);
        Assert.False(formation.IsPiContractPending);

        var batch = Assert.Single(formation.Batches);
        Assert.Equal(6m, batch.NetOutputQty);
    }

    /// <summary>
    /// `Q_C` 恰好等于 `Min`：边界合法，批净量为 `Min`（既不被抬到 Min 以上，也不被拒绝）。
    /// </summary>
    [Fact]
    public void Q_C恰好等于Min_合法()
    {
        var formation = PhaseTwoInitialScheduler.FormExecutionBatches(
            Demand(10m), Policy(min: 10m, max: 20m));

        Assert.True(formation.IsLegal, formation.ConflictReason);
        Assert.Equal(10m, Assert.Single(formation.Batches).NetOutputQty);
    }

    /// <summary>
    /// `Q_C < Min` 且允许拆批：候选集里的每个方案都必须**总量守恒**（Σ 批净量 = Q_C），
    /// 不得为了满足 Min 而扩量、造零批或负尾差。
    /// </summary>
    [Fact]
    public void Q_C小于Min且允许拆批_候选总量守恒()
    {
        var demand = Demand(6m);
        var policy = Policy(min: 10m, max: 20m, allowSplit: true);
        var baseline = PhaseTwoInitialScheduler.FormExecutionBatches(demand, policy);

        var candidates = PhaseTwoInitialScheduler.EnumerateLegalBatchPlanCandidates(
            demand, policy, baseline);

        Assert.NotEmpty(candidates);
        Assert.All(candidates, c =>
        {
            Assert.True(c.IsLegal, c.ConflictReason);
            Assert.NotEmpty(c.Batches);
            Assert.Equal(6m, c.Batches.Sum(b => b.NetOutputQty));
            Assert.All(c.Batches, b => Assert.True(b.NetOutputQty > 0m));
        });
    }
}
