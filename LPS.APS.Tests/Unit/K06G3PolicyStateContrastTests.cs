using System;
using System.Collections.Generic;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **G3 人工反例：Batch Policy 四态同夹具并列对照**（0号位 v2.30 §G3 / 06 :17 / 文件3 §2）。
///
/// <para><b>为什么单独成组</b>：既有用例已分别覆盖 `Invalid` / `Unavailable` 的端到端出口
/// （`ExecutionBatchDraftTests` 1151 / 1176 / 1358 / 1415），但它们的夹具各不相同，
/// **没有一组「只改状态位、其余输入完全相同」的并列反例** —— 那正是证明「四态不可互相冒充」的最小证据。</para>
///
/// <para><b>本组口径（逐字对齐冻结）</b>：</para>
/// <list type="bullet">
///   <item>`Valid` → `Valid`，且必须取到同键参数行；取不到 ⇒ 载体与载荷不一致 ⇒ `Unknown`；</item>
///   <item>`Missing` → `Missing`（**唯一**允许走 `Q_C` 软 Preferred 兜底的状态）；</item>
///   <item>`Invalid` → `Invalid`（「存在 INVALID 匹配时不得假装 MISSING 兜底」）；</item>
///   <item>`Unavailable` → `Unknown`（技术失败不得直接视为 MISSING）；</item>
///   <item>载体缺键 / 状态值越域 → `Unknown`（C-2 / C-3，不推断、不放行）。</item>
/// </list>
///
/// <para>纯内存、不连库、不跑 Phase2。</para>
/// </summary>
public sealed class K06G3PolicyStateContrastTests
{
    private const int MaterialId = 700001;
    private const int DeptId = 900;
    private const string Stage = "STAGE1";

    /// <summary>四态共用夹具：唯一差别只有 <paramref name="state"/>（及参数行是否给出）。</summary>
    private static PhaseTwoInitialScheduler.BatchPolicyResolution Resolve(
        BatchPolicyState state,
        bool withPolicyRow,
        bool omitStateEntry = false)
    {
        var contexts = new List<MaterialStageDepartmentContextDto>
        {
            new() { MaterialId = MaterialId, StageCode = Stage, ProductionDepartmentId = DeptId }
        };

        var policies = withPolicyRow
            ? new List<BatchPolicyRuleSnapshot>
            {
                new()
                {
                    MaterialId = MaterialId,
                    ProductionDepartmentId = DeptId,
                    MinExecutionBatchQty = 5m,
                    MaxExecutionBatchQty = 20m,
                    PreferredBatchQty = 10m,
                    AllowSplit = true
                }
            }
            : new List<BatchPolicyRuleSnapshot>();

        var snapshot = new SolverStrategySnapshot
        {
            BatchPolicyStates = omitStateEntry
                ? new List<BatchPolicyStateSnapshot>()
                : new List<BatchPolicyStateSnapshot>
                {
                    new()
                    {
                        MaterialId = MaterialId,
                        ProductionDepartmentId = DeptId,
                        State = state,
                        MatchSource = "SNAPSHOT_HIT"
                    }
                }
        };

        return PhaseTwoInitialScheduler.ResolveExecutionBatchPolicyCore(
            MaterialId, Stage, contexts, snapshot, policies);
    }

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

    /// <summary>Valid：判 Valid 且取到同键参数行（不是「状态说 Valid 就放行」）。</summary>
    [Fact]
    public void 同夹具_Valid_判Valid并取到参数行()
    {
        var r = Resolve(BatchPolicyState.Valid, withPolicyRow: true);

        Assert.Equal(PhaseTwoInitialScheduler.BatchPolicyMatchState.Valid, r.State);
        Assert.NotNull(r.Policy);
        Assert.Equal(5m, r.Policy!.MinExecutionBatchQty);
    }

    /// <summary>
    /// Valid 但参数行缺失 ⇒ 载体与载荷不一致 ⇒ **Unknown**（不得静默降级为空参数成批）。
    /// </summary>
    [Fact]
    public void 同夹具_Valid但缺参数行_判Unknown()
    {
        var r = Resolve(BatchPolicyState.Valid, withPolicyRow: false);

        Assert.Equal(PhaseTwoInitialScheduler.BatchPolicyMatchState.Unknown, r.State);
        Assert.Null(r.Policy);
    }

    /// <summary>
    /// Missing：判 Missing，不取行；**这是唯一允许按 `Q_C` 出软 Preferred 批的状态**。
    /// </summary>
    [Fact]
    public void 同夹具_Missing_判Missing且可走QC软兜底()
    {
        var r = Resolve(BatchPolicyState.Missing, withPolicyRow: false);

        Assert.Equal(PhaseTwoInitialScheduler.BatchPolicyMatchState.Missing, r.State);
        Assert.Null(r.Policy);

        // 软兜底：按 Q_C 原值出单批（与 NoPiBatchSoftPreferredTests 同一口径）。
        var formation = PhaseTwoInitialScheduler.FormExecutionBatches(Demand(30m), r.Policy);
        Assert.True(formation.IsLegal, formation.ConflictReason);
        Assert.Equal(30m, Assert.Single(formation.Batches).NetOutputQty);
    }

    /// <summary>
    /// Invalid：判 Invalid，**不冒充 Missing**（06 :281「存在 INVALID 匹配时不得假装 MISSING 兜底」）。
    /// </summary>
    [Fact]
    public void 同夹具_Invalid_判Invalid不冒充Missing()
    {
        var r = Resolve(BatchPolicyState.Invalid, withPolicyRow: false);

        Assert.Equal(PhaseTwoInitialScheduler.BatchPolicyMatchState.Invalid, r.State);
        Assert.NotEqual(PhaseTwoInitialScheduler.BatchPolicyMatchState.Missing, r.State);
        Assert.Null(r.Policy);
    }

    /// <summary>
    /// Unavailable（技术失败 / 状态不可获得）⇒ 映射 **Unknown**，不得直接视为 Missing。
    /// </summary>
    [Fact]
    public void 同夹具_Unavailable_映射Unknown不冒充Missing()
    {
        var r = Resolve(BatchPolicyState.Unavailable, withPolicyRow: false);

        Assert.Equal(PhaseTwoInitialScheduler.BatchPolicyMatchState.Unknown, r.State);
        Assert.NotEqual(PhaseTwoInitialScheduler.BatchPolicyMatchState.Missing, r.State);
        Assert.Null(r.Policy);
    }

    /// <summary>C-2：载体未覆盖本业务键 ⇒ Unknown，不推断 Missing。</summary>
    [Fact]
    public void 同夹具_载体缺键_判Unknown不推断()
    {
        var r = Resolve(BatchPolicyState.Valid, withPolicyRow: true, omitStateEntry: true);

        Assert.Equal(PhaseTwoInitialScheduler.BatchPolicyMatchState.Unknown, r.State);
        Assert.Null(r.Policy);
    }

    /// <summary>C-3：状态值越域 ⇒ Unknown（不按 Valid 放行）。</summary>
    [Fact]
    public void 同夹具_状态值越域_判Unknown()
    {
        var r = Resolve((BatchPolicyState)99, withPolicyRow: true);

        Assert.Equal(PhaseTwoInitialScheduler.BatchPolicyMatchState.Unknown, r.State);
        Assert.Null(r.Policy);
    }

    /// <summary>
    /// **真实零量 vs 未知**：`Q_C = 0` 是可证事实（不是未知），但即使状态为 Missing（唯一可软兜底的状态），
    /// 非正数量仍 **Fail Closed** —— 软兜底只管「合法 C 桶」，不把零量救成批。
    /// </summary>
    [Fact]
    public void 真实零量_即便状态Missing_仍FailClosed()
    {
        var r = Resolve(BatchPolicyState.Missing, withPolicyRow: false);
        Assert.Equal(PhaseTwoInitialScheduler.BatchPolicyMatchState.Missing, r.State);

        var formation = PhaseTwoInitialScheduler.FormExecutionBatches(Demand(0m), r.Policy);
        Assert.False(formation.IsLegal);
        Assert.True(formation.IsMissingPolicy);
        Assert.Empty(formation.Batches);
    }
}
