using System.Collections.Generic;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **G3：2号位 D2 真实样本（只读探针）在解析入口上的复核**（0号位 v2.30 §G3）。
///
/// <para><b>数据来源与边界</b>：值取自 2026-12-09 交付包 `20261209_D0_D1_D2.zip` 的三份 D2 样本
/// （manifest 已对收，SHA256 全部一致）：</para>
/// <list type="bullet">
///   <item>`D2_sample_MISSING_order15880281.json` — `7658834c…`；</item>
///   <item>`D2_sample_UNAVAILABLE_order15810535.json` — `c667801e…`；</item>
///   <item>`D2_sample_PI_OVER_order15893612.json` — `c26046d5…`。</item>
/// </list>
///
/// <para><b>只取本判定必需的最小输入</b>（物料/Stage/部门/MSDC/状态载体/参数行/净量/PI 号），
/// 其余字段与样本一致但不参与本判定。**这不是「完整 DTO 走实际入口」** ——
/// 2号位 明示 D2 是裁剪 JSON、不保证原类型完整反序列化；本组只证明「按样本自己给的字段，
/// 我方解析与样本记录的原因码一致」，不冒充 G3 入口级已完成。</para>
///
/// <para>纯内存、不连库、不跑 Phase2。</para>
/// </summary>
public sealed class K06G3D2RealSampleTests
{
    // ══════════════════════════════════════════════════════════════════════════
    // 样本一：MISSING / order 15880281 / 物料 909821 / BJ_MACH / 部门 940
    // ══════════════════════════════════════════════════════════════════════════

    private static LogicalProductionDemand MissingSampleDemand() => new()
    {
        LogicalDemandKey = "999725_1",
        PlanVersionId = 999725L,
        DomainKey = "FAMILY_CYL",
        AllocationSequence = 1,
        DemandKey = "ORDER_15880281_FINAL",
        OrderId = 15880281L,
        IsRootDemand = true,
        MaterialId = 909821,
        FactoryId = 2,
        StartStageCode = "BJ_MACH",
        NetOutputQty = 1m,
        PlannedProcessQty = 1m,
        ProductionInstructionNo = "16516834",
        DemandSequence = 1
    };

    /// <summary>
    /// 样本自述原因 = `BATCH_POLICY_MISSING`。按样本自己的状态载体（State=1 Missing、无参数行）复核：
    /// 解析必须是 `Missing`，且成批出口必须是 `IsMissingPolicy`（Fail Closed）—— 与样本记录一致。
    /// <para>注：本样本带真实 PI 号而 PI 事实未投影 ⇒ B-010 保守兜底不成立 ⇒ 不得凭空成批。</para>
    /// </summary>
    [Fact]
    public void D2_MISSING样本_解析Missing_成批出口与样本记录一致()
    {
        var resolution = PhaseTwoInitialScheduler.ResolveExecutionBatchPolicyCore(
            materialId: 909821,
            startStageCode: "BJ_MACH",
            stageDeptContexts: new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = 909821, StageCode = "BJ_MACH", ProductionDepartmentId = 940 },
                new() { MaterialId = 909821, StageCode = "BJ_SURF", ProductionDepartmentId = 1057 }
            },
            snapshot: new SolverStrategySnapshot
            {
                BatchPolicyStates = new List<BatchPolicyStateSnapshot>
                {
                    new() { MaterialId = 909821, ProductionDepartmentId = 940, State = BatchPolicyState.Missing, MatchSource = "NO_RULE_FOR_MATERIAL" },
                    new() { MaterialId = 909821, ProductionDepartmentId = 1057, State = BatchPolicyState.Missing, MatchSource = "NO_RULE_FOR_MATERIAL" }
                }
            },
            policies: new List<BatchPolicyRuleSnapshot>());

        Assert.Equal(PhaseTwoInitialScheduler.BatchPolicyMatchState.Missing, resolution.State);
        Assert.Null(resolution.Policy);

        var formation = PhaseTwoInitialScheduler.FormExecutionBatches(MissingSampleDemand(), resolution.Policy);

        // 样本记录的原因码在冻结节内是 BATCH_POLICY_MISSING ⇒ 我方出口同类，不擅改码。
        Assert.True(formation.IsMissingPolicy);
        Assert.False(formation.IsLegal);
        Assert.Empty(formation.Batches);
    }

    // ══════════════════════════════════════════════════════════════════════════
    // 样本二：UNAVAILABLE / order 15810535 / 物料 314450 / 部门 1100
    // ══════════════════════════════════════════════════════════════════════════

    private static LogicalProductionDemand UnavailableSampleDemand(string startStageCode) => new()
    {
        LogicalDemandKey = "999725_1",
        PlanVersionId = 999725L,
        DomainKey = "FAMILY_CYL",
        AllocationSequence = 1,
        DemandKey = "ORDER_15810535_FINAL_FG-MXQ12-50A_2",
        OrderId = 15810535L,
        IsRootDemand = true,
        MaterialId = 314450,
        FactoryId = 2,
        StartStageCode = startStageCode,
        NetOutputQty = 1m,
        PlannedProcessQty = 1m,
        ProductionInstructionNo = "17380142",
        DemandSequence = 1
    };

    private static PhaseTwoInitialScheduler.BatchPolicyResolution ResolveUnavailable(string startStageCode)
        => PhaseTwoInitialScheduler.ResolveExecutionBatchPolicyCore(
            materialId: 314450,
            startStageCode: startStageCode,
            stageDeptContexts: new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = 314450, StageCode = "CN_ASSY", ProductionDepartmentId = 1100 }
            },
            snapshot: new SolverStrategySnapshot
            {
                BatchPolicyStates = new List<BatchPolicyStateSnapshot>
                {
                    new() { MaterialId = 314450, ProductionDepartmentId = 1100, State = BatchPolicyState.Valid, MatchSource = "SNAPSHOT_HIT" }
                }
            },
            policies: new List<BatchPolicyRuleSnapshot>
            {
                new()
                {
                    MaterialId = 314450,
                    ProductionDepartmentId = 1100,
                    EffectiveFrom = new System.DateTime(2026, 10, 9, 10, 29, 1),
                    EffectiveTo = new System.DateTime(9999, 12, 31, 23, 59, 59),
                    MinExecutionBatchQty = 60m,
                    MaxExecutionBatchQty = 119m,
                    PreferredBatchQty = 119m,
                    AllowSplit = true,
                    AllowMerge = true
                }
            });

    /// <summary>
    /// **样本自述 UNAVAILABLE 的机制复现**：样本送达的 `StartStageCode` 是空串，
    /// 而部门只能由 `(物料, StageCode)` 反查 ⇒ 部门未知 ⇒ 载体按 `(物料, null)` 查不到条目
    /// ⇒ `Unknown`（即 `BATCH_POLICY_STATE_UNAVAILABLE` 的消费侧状态）。
    /// <para><b>只声明机制可复现</b>，不据此断言原 Run 的根因（原 Run 的 StartStageCode 是否为空需 2号位 核）。</para>
    /// </summary>
    [Fact]
    public void D2_UNAVAILABLE样本_按送达的空StartStage_解析Unknown()
    {
        var resolution = ResolveUnavailable(startStageCode: string.Empty);

        Assert.Equal(PhaseTwoInitialScheduler.BatchPolicyMatchState.Unknown, resolution.State);
        Assert.Null(resolution.Policy);
    }

    /// <summary>
    /// 同一份样本，若按 MSDC 把 Stage 补成 `CN_ASSY`：状态是 **Valid**、参数行取到
    /// `Min=60 / Max=119`，而样本净量 `Q_C=1 < Min` ⇒ **仍是合法成批**（Min 是经济软参数）。
    /// <para>这同时钉住 2号位 manifest §5 记录的「SEF 记 UNAVAILABLE、实取 State=0 Valid」这一差异：
    /// 差异可由「Stage 为空」完全解释，不需要假设我方状态映射有误。</para>
    /// </summary>
    [Fact]
    public void D2_UNAVAILABLE样本_按MSDC补Stage_解析Valid且Q_C小于Min仍合法()
    {
        var resolution = ResolveUnavailable(startStageCode: "CN_ASSY");

        Assert.Equal(PhaseTwoInitialScheduler.BatchPolicyMatchState.Valid, resolution.State);
        Assert.NotNull(resolution.Policy);
        Assert.Equal(60m, resolution.Policy!.MinExecutionBatchQty);
        Assert.Equal(119m, resolution.Policy.MaxExecutionBatchQty);

        var formation = PhaseTwoInitialScheduler.FormExecutionBatches(
            UnavailableSampleDemand("CN_ASSY"), resolution.Policy);

        Assert.True(formation.IsLegal, formation.ConflictReason);
        var batch = Assert.Single(formation.Batches);
        Assert.Equal(1m, batch.NetOutputQty);   // Q_C 原值：不抬到 Min=60
    }

    // ══════════════════════════════════════════════════════════════════════════
    // 样本三：PI_OVER / order 15893612 / 物料 1003465 / CN_MACH / 部门 941
    // ══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// 该样本自述原因是 `PI_LEGAL_QTY_OVER_LIMIT`（**PI 量门禁**下游原因，不是批策略原因）。
    /// 其状态载体与参数行（State=1 Missing、无参数行）在解析层只支持判 `Missing`；
    /// 本用例**只钉解析层事实**，不冒充复现了 PI 越限（那需要 PI 事实与 Stage 上下文）。
    /// </summary>
    [Fact]
    public void D2_PI_OVER样本_解析层判Missing_不据此冒充PI越限()
    {
        var resolution = PhaseTwoInitialScheduler.ResolveExecutionBatchPolicyCore(
            materialId: 1003465,
            startStageCode: "CN_MACH",
            stageDeptContexts: new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = 1003465, StageCode = "CN_MACH", ProductionDepartmentId = 941 }
            },
            snapshot: new SolverStrategySnapshot
            {
                BatchPolicyStates = new List<BatchPolicyStateSnapshot>
                {
                    new() { MaterialId = 1003465, ProductionDepartmentId = 941, State = BatchPolicyState.Missing, MatchSource = "NO_RULE_FOR_MATERIAL" }
                }
            },
            policies: new List<BatchPolicyRuleSnapshot>());

        Assert.Equal(PhaseTwoInitialScheduler.BatchPolicyMatchState.Missing, resolution.State);
        Assert.Null(resolution.Policy);

        // 首拒排点：按样本自带字段，批形成根因是**策略缺配**而不是 PI 越限
        //   ⇒ 样本无法复现自述的 PI_LEGAL_QTY_OVER_LIMIT（它没带 PI 事实与 Stage 基线）。
        //   这里钉住这一点，避免把「样本没给」误读成「我方 PI 门禁有误」。
        var demand = new LogicalProductionDemand
        {
            LogicalDemandKey = "999725_1",
            PlanVersionId = 999725L,
            DomainKey = "FAMILY_CYL",
            AllocationSequence = 1,
            DemandKey = "ORDER_15893612_FINAL",
            OrderId = 15893612L,
            IsRootDemand = true,
            MaterialId = 1003465,
            FactoryId = 2,
            StartStageCode = "CN_MACH",
            NetOutputQty = 805m,
            PlannedProcessQty = 805m,
            ProductionInstructionNo = "17288733",
            DemandSequence = 1
        };

        var formation = PhaseTwoInitialScheduler.FormExecutionBatches(demand, resolution.Policy);
        Assert.True(formation.IsMissingPolicy);
        Assert.False(formation.IsLegal);
        Assert.Empty(formation.Batches);
    }
}
