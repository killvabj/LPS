namespace LPS.APS.Core.Dto;

/// <summary>
/// PI执行起点上下文（5号位计算，2号位消费）
///
/// 回答：该PI数量份额下一步应从哪个Stage/Operation继续进入有限产能排程
///
/// 【职责边界 - 2026-09-06冻结】
/// - 5号位负责计算执行起点（事实解释）
/// - 2号位负责组装LogicalProductionDemand
/// - 1号位负责从执行起点开始的时间资源求解
///
/// 不是Supply、不是Position身份、不是Allocation对象
/// 不形成Operation级Pegging
/// 不要求独立建表，优先作为批量DTO/运行上下文消费
/// </summary>
public sealed class NextOperationContextDto
{
    /// <summary>
    /// 生产指示号
    /// </summary>
    public string ProductionInstructionNo { get; init; } = string.Empty;

    /// <summary>
    /// 物料ID
    /// </summary>
    public int MaterialId { get; init; }

    /// <summary>
    /// 物料编码
    /// </summary>
    public string MaterialCode { get; init; } = string.Empty;

    /// <summary>
    /// 工厂ID
    /// </summary>
    public int FactoryId { get; init; }

    /// <summary>
    /// 工厂编码
    /// </summary>
    public string FactoryCode { get; init; } = string.Empty;

    /// <summary>
    /// 关联的PositionType（STAGE_WAITING/INTERPLANT_TRANSIT/UNLOCATED等）
    /// </summary>
    public string PositionType { get; init; } = string.Empty;

    /// <summary>
    /// 该执行起点的数量（同一PI可有多个切片，Σ SliceQty = 需要继续生产的PI Position数量）
    /// </summary>
    public decimal SliceQty { get; init; }

    /// <summary>
    /// **该份额所在段**（累计片＝最后完工段）——**不是"下一步起点"**。
    /// 下一步 Stage 看快照 `ProductionInstructionPositionSnapshot.NextStageCode`；
    /// 本段续排工序看 <see cref="StartOperationCode"/>（null＝本段无未完工序）。
    /// （2026-12-04 5号位 定案：两字段分工，避免把已完工段当起点重排。）
    /// </summary>
    public string StartStageCode { get; init; } = string.Empty;

    /// <summary>
    /// 从哪个小工序继续（需要精确到小工序时填写，否则为null）
    ///
    /// ⚠️ 2026-11-26 P4 注记：字段名虽为 Code，其值当前实为 **MES 工序名（OperationName）**，
    ///    非 APS `RoutingOperation.OperationCode`——计算器各调用点传入的是
    ///    `OperationProgressFact.OperationName` / DAG 前沿的 `OpName`。
    ///    与 `ExistingExecutionSliceDto.StartOperationCode`（真正 OperationCode、另有独立 StartOperationName）
    ///    **同名不同义**，消费方勿混；正名（改名或补 OperationName 字段）属契约变更，须联签，本轮不动。
    /// </summary>
    public string? StartOperationCode { get; init; }

    /// <summary>
    /// Routing稳定引用（RoutingKey/RoutingVersion或等价标识）
    /// </summary>
    public string? RoutingKey { get; init; }

    /// <summary>
    /// 是否为UNLOCATED（按保守规则返回最早可信Stage/Operation）
    /// </summary>
    public bool IsUnlocated { get; init; }

    /// <summary>
    /// 数据截止时间
    /// </summary>
    public DateTime? DataCutoffTime { get; init; }   // c04e9c9函5-04：源事实切面时刻（非计算时钟）；无据=null 保留未知

    /// <summary>
    /// 关联的PI Position ID（用于追溯）
    /// </summary>
    public long? SourcePositionId { get; init; }

    /// <summary>
    /// 问题信息（存在异常时）
    /// </summary>
    public string? IssueCode { get; init; }

    /// <summary>
    /// 问题描述
    /// </summary>
    public string? IssueMessage { get; init; }
}
