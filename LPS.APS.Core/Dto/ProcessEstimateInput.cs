namespace LPS.APS.Core.Dto;

/// <summary>
/// 工艺异常降级用的**估算输入**（0号位 2026-11-29 §3.2/§3.5/§3.6；1号位 2026-11-29 §一 方案 B）。
///
/// 【分工】2号位 提供逐 OP 事实；1号位 汇总后**一次性**秒→分钟：
///   `EstimatedMinutes = Σ(Ops[i].RemainingQty × Ops[i].DurationSeconds) / 60`
///   （2026-11-30 更正：旧 `OpAverageSeconds × RemainingQty` 已被 0号位 11-29 §2 否掉，仅保留字段兼容展示）。
/// 【键】`(LogicalDemandKey, StageCode)` —— 逐需求、逐 Stage；同一需求可有多个 Stage 行。
/// 【边界】本集合为空 ⇒ 无估算输入，1号位 按既有逻辑走（不产估算段），现有行为逐字不变。
///   估算只进 `StageTiming`／`DemandCompletion`，不产 Task、不占资源、不释放占用、不补造 RouteCode/PathId/Operation。
/// 【归属】`Core` = 2号位 辖区；1号位 只读消费，不在其工程内加字段。
/// </summary>
public sealed class ProcessEstimateInput
{
    /// <summary>需求键（与 `LogicalProductionDemand.LogicalDemandKey` 同域）。</summary>
    public string LogicalDemandKey { get; init; } = string.Empty;

    /// <summary>大工艺阶段码（如 `CN_MACH`）。</summary>
    public string StageCode { get; init; } = string.Empty;

    // ── 2026-12-02（PM 11-29 §2）：多份额唯一血缘，不能只靠 PI/Material/WO ──────────
    /// <summary>生产指示号（PI）。</summary>
    public string? ProductionInstructionNo { get; init; }
    /// <summary>MES 工单号（A/B 续单的真实工单）。</summary>
    public string? MESWorkOrderNo { get; init; }
    /// <summary>需求分配序号（本 Run 内唯一，1号位 用来对齐同一需求/份额）。</summary>
    public long AllocationSequence { get; init; }
    /// <summary>物料 Id（与 PI、WO、Stage、Slice 一起构成多份额键）。</summary>
    public int MaterialId { get; init; }
    /// <summary>需求键（`LogicalProductionDemand.DemandKey`，ORDER_…；与 LogicalDemandKey 不同命名空间）。</summary>
    public string? DemandKey { get; init; }
    /// <summary>片键（含 `/WO:`、多片 `#S{n}` 的完整逻辑键；用于 Slice 级对齐）。</summary>
    public string? SliceKey { get; init; }

    /// <summary>
    /// **仅兼容展示，不作计算依据**（2026-11-30 更正）：旧口径「同物料同 Stage 各道工序算术平均」已被
    /// 0号位 11-29 §2 否掉；计算改走 <see cref="Ops"/> 逐条求和。本字段由我方按 Ops 均值回填，仅供回溯/展示。
    /// </summary>
    public decimal OpAverageSeconds { get; init; }

    /// <summary>
    /// **仅兼容展示，不作计算依据**（2026-11-30 更正）：旧口径的 Stage 级剩余量乘均值已被否掉；
    /// 计算改走 <see cref="Ops"/>。本字段回填为 Ops 剩余量之和，仅供回溯/展示。
    /// </summary>
    public decimal RemainingQty { get; init; }

    /// <summary>
    /// **逐未完成 OP 明细**（0号位 2026-11-29 §2：不能按 Stage 剩余量 × 均值）。
    ///
    /// <para>每个元素＝一条未完成工序：权威剩余量（已按本需求承接份额分摊）× 该 OP 有效工时（秒）。
    /// 1号位 汇总 `Σ(RemainingQty × DurationSeconds)` 后**一次性**秒→分钟；
    /// 2号位 只给事实，不在这里算分钟。</para>
    ///
    /// <para>为空 ⇒ 本 Stage 无可用逐 OP 事实（缺量或缺工时）⇒ 1号位 走 Stage LT / 未闭合。</para>
    /// </summary>
    public IReadOnlyList<ProcessEstimateOpInput> Ops { get; init; } = Array.Empty<ProcessEstimateOpInput>();
}

/// <summary>
/// 逐 OP 估算事实（0号位 2026-11-29 §2）。
/// </summary>
public sealed class ProcessEstimateOpInput
{
    /// <summary>工序名（MES 加工/组装侧识别键；`OperationProgressSnapshot.OperationName`）。</summary>
    public string OperationName { get; init; } = string.Empty;

    /// <summary>APS 工序码（`RoutingOperation.OperationCode`；可空，仅追溯）。</summary>
    public string? OperationCode { get; init; }

    /// <summary>
    /// 该 OP 分摊到本需求的**权威剩余量**：&gt;0＝未完成；0＝已完成（不计）；**null＝无权威事实**
    /// （如源侧无该 OP 报工行）⇒ 整条估算不可用，走 Stage LT，不得假定为 0 或补数。
    /// </summary>
    public decimal? RemainingQty { get; init; }

    /// <summary>该 OP 的**有效工时（秒）**。</summary>
    public decimal DurationSeconds { get; init; }

    /// <summary>工时来源：`REAL_OP`＝真实 `StandardDuration`；`OP_AVERAGE`＝同物料同 Stage 可比平均。</summary>
    public string Source { get; init; } = ProcessEstimateOpSource.RealOp;

    /// <summary>实际路径（A/B 必须取真实路径；不跨路径混合）。</summary>
    public string? RouteCode { get; init; }

    /// <summary>实际路径序号（与 `RouteCode` 成对）。</summary>
    public int? PathId { get; init; }
}

/// <summary>逐 OP 工时来源词表（禁止魔法字符串）。</summary>
public static class ProcessEstimateOpSource
{
    public const string RealOp = "REAL_OP";
    public const string OpAverage = "OP_AVERAGE";
}
