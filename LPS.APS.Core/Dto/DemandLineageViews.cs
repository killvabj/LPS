using System;
using System.Collections.Generic;

namespace LPS.APS.Core.Dto;

/// <summary>
/// **需求血缘读视图**（0号位 2026-12-02 v1.1 §三：「对 5 交付正式 Query／真实字段及稳定关联」）。
///
/// <para><b>树的层级与键</b>：`Order → OrderBomRequestLink(BOM批次/BOMNO/Workset) → Demand(DemandKey)`
///   → ①时间（A34，片级 `LogicalDemandKey`）／②任务边（ATS→Task）／③供给边（PSA）。
///   三支共用同一个 `DemandKey`（`ORDER_{OrderId}_{Material}_{Factory}`）。</para>
///
/// <para><b>供给边为什么是空的（必须如实标，不得假装连上）</b>：
///   冻结 07 v5.1.18／08 v5.1.8.12 的 `PeggingSupplyAllocation` **全部列（Id 外 33 个业务列）里没有任何需求身份键**
///   （只有 `RootOrderId/DemandFactoryCode/DemandStageCode/DemandQty` 这些**属性列**）。
///   实测 PV999692：A34↔PSA 按 `AllocationSequence`＝0、按 `(RootOrderId, MaterialId)` 仅 **118/51,009 个 (订单,物料) 组**。
///   ⇒ 按合同**无法**把 PSA 行连到某条需求上；本视图因此只给
///   <see cref="SupplyLinked"/>=false 与原因，**不按模糊键拼**。</para>
///
/// <para><b>数量口径</b>：`DemandNetQtySum`／`TaskShareQty` 是**两侧各自聚合后的算术值**；
///   `ArithmeticGap` 只作读侧对账提示，**不是未排权威量**（0号位已明确 6,723 只是算术差）。
///   未排权威量仍在 `ScheduleExplanationFact` 的 `UnscheduledQty` 与 1号位 出口，本视图不复制第二份账。</para>
/// </summary>
public sealed class DemandLineageView
{
    /// <summary>需求公共键（与 A34/ATS 同域）。</summary>
    public string DemandKey { get; init; } = string.Empty;

    public long? OrderId { get; init; }
    public long? OrderCanonicalId { get; init; }
    public int MaterialId { get; init; }
    public string? MaterialCode { get; init; }
    public int? DemandFactoryId { get; init; }

    /// <summary>时间事实（A34 若干行＝该需求下各片）。空数组＝该需求无时间结果（旧 PV 或未产行）。</summary>
    public IReadOnlyList<DemandStageTimingResultView> Timing { get; init; }
        = Array.Empty<DemandStageTimingResultView>();

    /// <summary>任务边（ATS→Task）。空数组 ＝ 该需求没有真实 Task 承接（可能全为供给承接或未排）。</summary>
    public IReadOnlyList<DemandLineageTaskView> Tasks { get; init; }
        = Array.Empty<DemandLineageTaskView>();

    /// <summary>BOM 锚点（来自 `OrderBomRequestLink`）。null ＝ 该订单无请求链接（见 C-3 的 anti-join 分类）。</summary>
    public DemandLineageBomView? Bom { get; init; }

    /// <summary>Σ A34 `DemandNetQty`（片级净量之和）。</summary>
    public decimal DemandNetQtySum { get; init; }

    /// <summary>Σ ATS `ShareQty`（真实 Task 承接的净合格份额）。</summary>
    public decimal TaskShareQty { get; init; }

    /// <summary>
    /// `DemandNetQtySum − TaskShareQty` 的**算术差**。仅作读侧对账提示：
    /// 它同时包含「仅计时」「供给承接」「未排」等多种成因，**不得直接当未排量**。
    /// </summary>
    public decimal ArithmeticGap { get; init; }

    /// <summary>
    /// **供给边是否可连**。当前恒 `false`：PSA 无需求身份列（冻结契约如此，不是我方缺失）。
    /// 消费侧必须据此显示「供给无需求关联」，不得自行按订单+物料拼。
    /// </summary>
    public bool SupplyLinked => false;

    /// <summary>供给边不可连的原因（固定文案，避免各处各说）。</summary>
    public string SupplyLinkNote { get; init; } = string.Empty;

    /// <summary>
    /// 合法空态说明（逐条）：例如「无时间结果＝旧 PV 未提供明细，不得反推没有需求」、
    /// 「无任务边＝可能全为供给承接」。**空数组不代表异常。**
    /// </summary>
    public IReadOnlyList<string> EmptyStateNotes { get; init; } = Array.Empty<string>();
}

/// <summary>需求下的**任务边**：一条 ATS 份额 ＋ 其 Task 摘要。</summary>
public sealed class DemandLineageTaskView
{
    public long AllocationSequence { get; init; }
    public long TaskId { get; init; }
    public string? TaskNo { get; init; }
    public string? StageCode { get; init; }
    public string? OperationCode { get; init; }
    public string? RouteCode { get; init; }
    public int? PathId { get; init; }
    public DateTime? PlannedStartTime { get; init; }
    public DateTime? PlannedEndTime { get; init; }
    /// <summary>本需求由该 Task 承接的净合格份额。</summary>
    public decimal ShareQty { get; init; }
    public string? MESWorkOrderNo { get; init; }
}

/// <summary>需求的 BOM 锚点。</summary>
public sealed class DemandLineageBomView
{
    public string? BatchNo { get; init; }
    public string? RequestedBOMNO { get; init; }
    public string? ResolvedBOMNO { get; init; }
    public long? RepWorksetId { get; init; }
    public string? LinkStatus { get; init; }
}
