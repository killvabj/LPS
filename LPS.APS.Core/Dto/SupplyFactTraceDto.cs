namespace LPS.APS.Core.Dto;

/// <summary>
/// 供应事实原始追溯DTO（5号位提供给4号位）
///
/// 用于页面查看Procurement/VMI/Received/Transit原始供应事实
/// 来源：SupplyFact_Pipeline（采购/Transit）；RECEIVED 腿自 2026-11-24 停用（Owner 判定 ext_ERP_Received_ByDocument_View 暂不使用），SourceType='RECEIVED' 暂不再出现
/// </summary>
public sealed class SupplyFactTraceDto
{
    /// <summary>
    /// 来源类型：SUPPLY_PIPELINE / RECEIVED
    /// </summary>
    public string SourceType { get; init; } = string.Empty;

    /// <summary>
    /// 供应类型（PURCHASE_IN_TRANSIT / OPEN_PO_REMAINING / VMI_ONSITE / ARRIVED_NOT_RECEIVED / INTERPLANT_IN_TRANSIT / SHIPPING_INSTRUCTION / PRODUCTION_INSTRUCTION）
    /// </summary>
    public string SupplyType { get; init; } = string.Empty;

    /// <summary>
    /// 物料编码
    /// </summary>
    public string MaterialCode { get; init; } = string.Empty;

    /// <summary>
    /// 物料ID
    /// </summary>
    public int MaterialId { get; init; }

    /// <summary>
    /// 工厂编码
    /// </summary>
    public string FactoryCode { get; init; } = string.Empty;

    /// <summary>
    /// 仓库编码
    /// </summary>
    public string? WarehouseCode { get; init; }

    /// <summary>仓库名称（12-10 Q3-①：`ext_MES_ProcessCode_View.processname` 页内批量解析，
    /// 与供需追溯 P07-R22 同一字典件；字典未命中=null=未提供，不空串冒充）。</summary>
    public string? WarehouseName { get; set; }

    /// <summary>
    /// 数量
    /// </summary>
    public decimal Quantity { get; init; }

    /// <summary>
    /// ERP原始ETA
    /// </summary>
    public DateTime? Eta { get; init; }

    /// <summary>
    /// PO发行日期
    /// </summary>
    public DateTime? ReleaseDate { get; init; }

    /// <summary>
    /// APS统一可用时间
    /// </summary>
    public DateTime? AvailableTime { get; init; }

    /// <summary>
    /// 承诺状态
    /// </summary>
    public string? CommitmentStatus { get; init; }

    /// <summary>
    /// 源单据号
    /// </summary>
    public string? SourceDocumentNo { get; init; }

    /// <summary>
    /// 源单据行号
    /// </summary>
    public string? SourceDocumentLineNo { get; init; }

    /// <summary>
    /// 来源系统
    /// </summary>
    public string? SourceSystem { get; init; }

    /// <summary>
    /// 源更新时间
    /// </summary>
    public DateTime? SourceUpdatedAt { get; init; }

    /// <summary>
    /// 是否有效
    /// </summary>
    public bool IsActive { get; init; }

    /// <summary>
    /// 同步时间
    /// </summary>
    public DateTime? SyncedAt { get; init; }

    /// <summary>
    /// 单据类型（07 v5.1.17 **冻结五值** STOCK/SHIPPING_INSTRUCTION/PURCHASE_ORDER/PRODUCTION_INSTRUCTION/PIPELINE）。
    /// RECEIVED 腿（停用前）= SHIPPING/PRODUCTION_INSTRUCTION；
    /// 12-10 Q4 起 **SUPPLY_PIPELINE 腿同样出值**（写侧 `PeggingOrchestrator.MapPipelineDocumentType` 同源映射：
    /// OPEN_PO_REMAINING→PURCHASE_ORDER、PURCHASE_IN_TRANSIT/ARRIVED_NOT_RECEIVED→PIPELINE、
    /// VMI_ONSITE→STOCK（与库存同值不可回分，有意合并）、未知细分→null=未提供）。
    /// ⇒「本行是否真实 PO 行」= `documentType == 'PURCHASE_ORDER'`，**禁由单号形态反推**（实测前缀 CC/PO/TR/POT 混杂不可判）。
    /// </summary>
    public string? DocumentType { get; init; }

    /// <summary>
    /// Received特有：最后收货时间
    /// </summary>
    public DateTime? LastReceivedAt { get; init; }
}

/// <summary>
/// A9 页形状响应（12-10 4号位两件件）：`{ items, total }`——
/// <c>total</c>=**当前筛选条件＋授权范围内**的总行数（与 items 同一 WHERE 单源；0=真值不省略），
/// <c>items</c>=skip/take 作用在**合并后全量**上的本页行（旧"每腿截断再跳页"形态废止）。
/// 信封（code/message/data）不变，仅 data 由裸数组换为本形状——4号位 两形状兼容已自持。
/// </summary>
public sealed class SupplyFactTracePageDto
{
    public List<SupplyFactTraceDto> Items { get; init; } = new();
    public int Total { get; init; }
    /// <summary>回显本次页参数（页码计算与"越界不空报"核对用）。</summary>
    public int Skip { get; init; }
    public int Take { get; init; }
}
