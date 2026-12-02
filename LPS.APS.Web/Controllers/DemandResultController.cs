using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LPS.APS.Application.Services.Query;
using LPS.APS.Core.Authorization;
using LPS.APS.Core.Dto;
using LPS.APS.Core.Interfaces;
using LPS.APS.Shared.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace LPS.APS.Web.Controllers;

/// <summary>
/// 需求结果只读接口（A34/A35 两张结果表；**由 5号位 做前端对接，我方只出服务**）。
///
/// 路由规范：
///   GET /api/demand-result/stage-timing?planVersionId=…      - A34 需求级时间结果
///   GET /api/demand-result/technical-issues?planVersionId=…  - A35 需求级技术异常
///
/// 【职责边界】
/// - 只读：不重算 Pegging、不写库、不改 PV/Run 状态；
/// - 返回的是**计划结果事实**：`TIMING_ONLY` 不是 Task、不是承诺供给（`CompletionTimeCertain`
///   只表示时间依据可信，true 也只是非承诺的时间下界）；
/// - `PlanVersionId` 必填——跨 PV 取数会把不同 Run 的时间混在一起；
/// - 分页：`HasMore/NextSkip` 必须透传给调用方，**不得把一页当全部**（内部 5,000 硬上限，多探测 1 行）。
///
/// 【数据范围】按 `DataScopeTypes.Domain` 裁剪；全局范围传 null（全量），**无授权域传空集 ⇒ 查不到任何行**。
/// </summary>
[Authorize(Policy = PermissionCodes.PlanView)]
[ApiController]
[Route("api/demand-result")]
public class DemandResultController : ControllerBase
{
    private readonly IDemandResultQueryService _service;
    private readonly IDataScopeService _dataScopeService;
    private readonly ILogger<DemandResultController> _logger;

    public DemandResultController(
        IDemandResultQueryService service,
        IDataScopeService dataScopeService,
        ILogger<DemandResultController> logger)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _dataScopeService = dataScopeService ?? throw new ArgumentNullException(nameof(dataScopeService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    private int GetCurrentUserId()
        => int.TryParse(User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value, out var id) ? id : 0;

    /// <summary>
    /// A34：需求级时间结果（「这个需求哪天能交」）。
    /// </summary>
    /// <param name="planVersionId">必填。</param>
    /// <param name="logicalDemandKey">可选：精确到某个需求。</param>
    /// <param name="materialId">可选。</param>
    /// <param name="resultType">可选：`TASK_WITH_TIMING` / `TIMING_ONLY`。</param>
    /// <param name="timeStatus">可选：`CALCULATED` / `UNCERTAIN` / `UNAVAILABLE`。</param>
    /// <param name="usableOnly">true ⇒ 只返回时间可信的行（`CompletionTimeCertain=1`）。</param>
    /// <param name="skip">分页起点。</param>
    /// <param name="take">本页条数（默认 500，硬上限 5,000）。</param>
    [HttpGet("stage-timing")]
    public async Task<ApiResponse<DemandResultPage<DemandStageTimingResultView>>> QueryStageTiming(
        [FromQuery] int planVersionId,
        [FromQuery] string? logicalDemandKey = null,
        [FromQuery] int? materialId = null,
        [FromQuery] string? resultType = null,
        [FromQuery] string? timeStatus = null,
        [FromQuery] bool usableOnly = false,
        [FromQuery] int skip = 0,
        [FromQuery] int take = 500,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var domains = await ResolveDomainsAsync(cancellationToken);
            var page = await _service.QueryStageTimingAsync(
                planVersionId, logicalDemandKey, materialId, resultType, timeStatus, usableOnly,
                skip, take, domains, cancellationToken);

            return ApiResponse<DemandResultPage<DemandStageTimingResultView>>.Success(page);
        }
        catch (ArgumentOutOfRangeException ex)
        {
            return ApiResponse<DemandResultPage<DemandStageTimingResultView>>.Fail(400, ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "查询 A34 需求时间结果失败 PlanVersionId={PlanVersionId}", planVersionId);
            return ApiResponse<DemandResultPage<DemandStageTimingResultView>>.Fail(500, $"Query failed: {ex.Message}");
        }
    }

    /// <summary>
    /// **需求血缘**（0号位 2026-12-02 v1.1 §三：对 5 交付正式 Query）。
    /// GET /api/demand-result/lineage?planVersionId=…&amp;demandKey=…
    ///
    /// <para>返回该需求的三支：时间（A34，片级）／任务边（ATS→Task）／BOM 锚点（OBRL）。</para>
    /// <para><b>供给支恒不可连</b>：`PeggingSupplyAllocation` 冻结结构无需求身份键 ⇒ 返回
    /// `SupplyLinked=false` 与原因；**本接口不按 (订单,物料) 模糊拼接**，也不声称是「完整树」。</para>
    /// <para>查不到该需求 ⇒ 404 语义（`Success=false`），与「存在但两支为空」区分。</para>
    /// </summary>
    [HttpGet("lineage")]
    public async Task<ApiResponse<DemandLineageView>> QueryLineage(
        [FromQuery] int planVersionId,
        [FromQuery] string demandKey,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var domains = await ResolveDomainsAsync(cancellationToken);
            var lineage = await _service.QueryDemandLineageAsync(
                planVersionId, demandKey, domains, cancellationToken);

            return lineage is null
                ? ApiResponse<DemandLineageView>.Fail(404, $"未找到需求 {demandKey}（PV={planVersionId}）")
                : ApiResponse<DemandLineageView>.Success(lineage);
        }
        catch (ArgumentOutOfRangeException ex)
        {
            return ApiResponse<DemandLineageView>.Fail(400, ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "查询需求血缘失败 PlanVersionId={PlanVersionId} DemandKey={DemandKey}", planVersionId, demandKey);
            return ApiResponse<DemandLineageView>.Fail(500, $"Query failed: {ex.Message}");
        }
    }

    /// <summary>
    /// A35：需求级技术异常（「为什么排不出来」；不是业务延期原因）。
    /// </summary>
    /// <param name="planVersionId">必填。</param>
    /// <param name="logicalDemandKey">可选。</param>
    /// <param name="issueCode">可选：技术码（如 `MATERIAL_IDENTITY_AMBIGUOUS_CAST_MACH`）。</param>
    /// <param name="materialId">可选。</param>
    /// <param name="skip">分页起点。</param>
    /// <param name="take">本页条数（默认 500，硬上限 5,000）。</param>
    [HttpGet("technical-issues")]
    public async Task<ApiResponse<DemandResultPage<DemandScheduleTechnicalIssueView>>> QueryTechnicalIssues(
        [FromQuery] int planVersionId,
        [FromQuery] string? logicalDemandKey = null,
        [FromQuery] string? issueCode = null,
        [FromQuery] int? materialId = null,
        [FromQuery] int skip = 0,
        [FromQuery] int take = 500,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var domains = await ResolveDomainsAsync(cancellationToken);
            var page = await _service.QueryTechnicalIssuesAsync(
                planVersionId, logicalDemandKey, issueCode, materialId,
                skip, take, domains, cancellationToken);

            return ApiResponse<DemandResultPage<DemandScheduleTechnicalIssueView>>.Success(page);
        }
        catch (ArgumentOutOfRangeException ex)
        {
            return ApiResponse<DemandResultPage<DemandScheduleTechnicalIssueView>>.Fail(400, ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "查询 A35 技术异常失败 PlanVersionId={PlanVersionId}", planVersionId);
            return ApiResponse<DemandResultPage<DemandScheduleTechnicalIssueView>>.Fail(500, $"Query failed: {ex.Message}");
        }
    }

    /// <summary>
    /// 数据范围：全局 ⇒ null（不裁剪）；非全局 ⇒ 该用户的域值集合（可能是空集 ⇒ 查不到行）。
    /// 与 `ExplanationController` 等只读接口同一口径，不把「未授权」当「全部」。
    /// </summary>
    private async Task<IReadOnlyCollection<string>?> ResolveDomainsAsync(CancellationToken ct)
    {
        var scope = await _dataScopeService.ResolveScopeAsync(GetCurrentUserId(), ct);
        return scope.IsGlobal ? null : scope.GetValues(DataScopeTypes.Domain);
    }
}
