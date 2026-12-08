using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LPS.APS.Core.Dto;

namespace LPS.APS.Application.Services.Query;

/// <summary>
/// A34／A35 两张结果表的**读侧**（0号位 总表 §二：「两表同 PV 原子写／**Query**／清理」、
/// 「批量 Query→5号位」；§〇 职责分工：「2号位负责自身写侧、**Query** 和 MES MACH 业务」）。
///
/// <para><b>没有读侧会怎样</b>：数据落了库却无人可取——与改造前 `DemandCompletions` 只在内存、
/// 零消费是同一个后果。故 Query 是这两张表合同的组成部分，不是可选加分项。</para>
/// </summary>
public interface IDemandResultQueryService
{
    /// <summary>
    /// 按 PlanVersionId 查 A34 需求级时间结果。
    /// </summary>
    /// <param name="planVersionId">**必填**。跨 PV 取数会把不同 Run 的时间混在一起，故不提供"全部 PV"。</param>
    /// <param name="logicalDemandKey">可选：精确到某个需求。</param>
    /// <param name="materialId">可选：精确到某个物料。</param>
    /// <param name="resultType">可选：<c>TASK_WITH_TIMING</c> / <c>TIMING_ONLY</c>。</param>
    /// <param name="timeStatus">可选：<c>CERTAIN</c> / <c>UNCERTAIN</c> / <c>UNKNOWN</c>。</param>
    /// <param name="usableOnly">
    /// true ⇒ 只返回 **时间可信** 的行（`CompletionTimeCertain = 1`）。
    /// ⚠ 可信 ≠ 承诺（0号位 2026-12-03 v1.5 §2.5 第四）：该筛选只过滤「缺 LT／缺 WORK 窗的估值行」，
    /// 不代表这些需求已对客户承诺；承诺状态只看 `PeggingSupplyAllocation.CommitmentStatus`。
    /// </param>
    /// <param name="domainKeys">
    /// 可选：按域裁剪（4号位 数据范围）。`null` ＝ 全量（全局范围）；**空集合 ＝ 无可授权域 ⇒ 返回空**，
    /// 与其它读接口 `DataScopeTypes.Domain` 口径一致（不把「没授权」当成「全部」）。
    /// </param>
    /// <remarks>
    /// **分页语义（0号位 v1.20 §二十四.3）**：返回 <see cref="DemandResultPage{T}"/>，
    /// `HasMore = true` 表示还有下一批；**不得把"本页 5,000 条"当成全部**。
    /// 内部多探测 1 行，不跑全量 `COUNT(*)`。
    /// </remarks>
    Task<DemandResultPage<DemandStageTimingResultView>> QueryStageTimingAsync(
        int planVersionId,
        string? logicalDemandKey = null,
        int? materialId = null,
        string? resultType = null,
        string? timeStatus = null,
        bool usableOnly = false,
        int skip = 0,
        int take = 500,
        IReadOnlyCollection<string>? domainKeys = null,
        CancellationToken ct = default);

    /// <summary>
    /// 按 PlanVersionId 查 A35 技术异常。
    /// </summary>
    /// <param name="planVersionId">**必填**，理由同上。</param>
    /// <param name="logicalDemandKey">可选。</param>
    /// <param name="issueCode">可选：技术异常码。</param>
    /// <param name="materialId">可选。</param>
    /// <summary>
    /// **需求血缘**（0号位 2026-12-02 v1.1 §三：「对 5 交付正式 Query／真实字段及稳定关联」）。
    ///
    /// <para>按 `PlanVersionId + DemandKey` 返回该需求的三支：时间（A34，片级若干行）／任务边（ATS→Task）／BOM 锚点（OBRL）。
    /// `DemandKey` 是 A34 与 ATS **已经在用的同一个键**，不是新造标识。</para>
    ///
    /// <para><b>供给支恒不可连</b>：`PeggingSupplyAllocation` 冻结 DDL 全部列中**没有需求身份键**
    /// ⇒ 视图返回 `SupplyLinked=false` 与原因，**不按 (订单,物料) 之类的模糊键拼**（实测仅 118/51,009 个(订单,物料)组命中）。</para>
    ///
    /// <para>查不到该需求（本 PV 无该键的任何行）⇒ 返回 `null`，由调用方区分 404 与空态。</para>
    /// </summary>
    Task<DemandLineageView?> QueryDemandLineageAsync(
        int planVersionId,
        string demandKey,
        IReadOnlyCollection<string>? domainKeys = null,
        CancellationToken ct = default);

    Task<DemandResultPage<DemandScheduleTechnicalIssueView>> QueryTechnicalIssuesAsync(
        int planVersionId,
        string? logicalDemandKey = null,
        string? issueCode = null,
        int? materialId = null,
        int skip = 0,
        int take = 500,
        IReadOnlyCollection<string>? domainKeys = null,
        CancellationToken ct = default);
}