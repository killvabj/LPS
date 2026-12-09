using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using LPS.APS.Core.Authorization;
using LPS.APS.Core.Interfaces;
using LPS.APS.BusinessRules.Services;
using LPS.APS.Core.Dto;
using LPS.APS.Shared.Models;
using Microsoft.AspNetCore.Mvc;

namespace LPS.APS.Web.Controllers;

/// <summary>
/// Supply/Pegging Trace供需追溯控制器（5号位提供给4号位）
///
/// 路由规范：
///   GET /api/pegging-trace?planVersionId=              - Pegging分配列表查询
///   GET /api/pegging-trace/order/{orderId}?planVersionId=  - 按订单查询Pegging分配
///   GET /api/pegging-trace/summary?planVersionId=      - Pegging Trace汇总
///
/// 【职责边界】
/// - 5号位提供只读查询接口，直接读取PeggingSupplyAllocation表
/// - 不重算Allocation，不修改分配结果
/// </summary>
[Authorize(Policy = PermissionCodes.PlanView)]
[ApiController]
[Route("api/pegging-trace")]
public class PeggingTraceController : ControllerBase
{
    private readonly PeggingTraceService _service;
    private readonly IDataScopeService _dataScopeService;
    private readonly ILogger<PeggingTraceController> _logger;

    public PeggingTraceController(
        PeggingTraceService service,
        IDataScopeService dataScopeService,
        ILogger<PeggingTraceController> logger)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _dataScopeService = dataScopeService ?? throw new ArgumentNullException(nameof(dataScopeService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>解析当前登录用户 Id（无效返回 0 → 范围解析为拒绝全部，安全默认）</summary>
    private int GetCurrentUserId()
        => int.TryParse(User.FindFirst(ClaimTypes.NameIdentifier)?.Value, out var id) ? id : 0;

    /// <summary>
    /// 查询Pegging分配列表。
    /// commitmentStatus 支持 'UNKNOWN'（=未标注，匹配 NULL，与汇总同口径）；
    /// ⚠️ orderNo 依赖 RootOrderNo/CurrentOrderNo——dev 现全 NULL（写入侧归 2号位），实际筛选用 <c>rootOrderId</c>（100% 非空）。
    /// </summary>
    [HttpGet]
    public async Task<ApiResponse<List<PeggingTraceDto>>> Query(
        [FromQuery] int planVersionId,
        [FromQuery] string? materialCode = null,
        [FromQuery] string? supplyType = null,
        [FromQuery] string? commitmentStatus = null,
        [FromQuery] string? orderNo = null,
        [FromQuery] string? supplyDocumentNo = null,
        [FromQuery] string? demandFactoryCode = null,     // P07 H1：逗号多值
        [FromQuery] string? supplyFactoryCode = null,     // P07 H1：逗号多值
        [FromQuery] string? supplyDocumentType = null,    // P07 H3：逗号多值（现库列全 NULL，见裁决函）
        [FromQuery] string? supplyWarehouseCode = null,   // P07-R9（12-01）：仓码逗号多值（列现值全空，谓词已备）
        [FromQuery] string? supplySourceKey = null,       // P07-R13：来源级下钻（列表行 supplySourceKey 原值）
        [FromQuery] string? rootOrderIds = null,   // P07 v1.5 Q6：根订单 Id 逗号列表（批量需求口径）
        [FromQuery] long? rootOrderId = null,
        [FromQuery] int skip = 0,
        [FromQuery] int take = 100,
        [FromQuery] string? lateState = null,   // P08-Q1（12-09）：晚到三态逗号多值（列表支持 LATE/ON_TIME；UNDETERMINED 仅 /count）
        CancellationToken cancellationToken = default)
    {
        try
        {
            var scope = await _dataScopeService.ResolveScopeAsync(GetCurrentUserId(), cancellationToken);

            // 过滤：Pegging Trace 主对象 = Demand，Factory Scope = DemandFactoryCode（31-0 Q2 裁决）。
            // 空参按授权范围收窄结果集，避免越权返回全域数据。
            var allowedFactories = scope.GetValues(DataScopeTypes.Factory);

            var result = await _service.QueryAsync(
                planVersionId: planVersionId, materialCode: materialCode, supplyType: supplyType,
                commitmentStatus: commitmentStatus,
                orderNo: orderNo, supplyDocumentNo: supplyDocumentNo, rootOrderId: rootOrderId,
                demandFactoryCode: demandFactoryCode, supplyFactoryCode: supplyFactoryCode,
                supplyDocumentType: supplyDocumentType,
                supplyWarehouseCode: supplyWarehouseCode, supplySourceKey: supplySourceKey, rootOrderIds: rootOrderIds,
                skip: skip, take: take, ct: cancellationToken,
                allowedFactories: allowedFactories, lateState: lateState);

            return ApiResponse<List<PeggingTraceDto>>.Success(result);
        }
        catch (ArgumentException ex)
        {
            return ApiResponse<List<PeggingTraceDto>>.Fail(400, ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to query pegging trace");
            return ApiResponse<List<PeggingTraceDto>>.Fail(500, $"Query failed: {ex.Message}");
        }
    }

    /// <summary>
    /// 筛选后总数（**R2.1，11-14 4号位件**，形状 B）：`GET /api/pegging-trace/count?<与列表完全相同的筛选参数>`
    /// ⇒ `{ total }`。与列表**同一 WHERE 文本、同一数据范围**；前端零改动（多发一次并发请求即可）。
    /// </summary>
    [HttpGet("count")]
    public async Task<ApiResponse<PeggingTraceCountDto>> Count(
        [FromQuery] int planVersionId,
        [FromQuery] string? materialCode = null,
        [FromQuery] string? supplyType = null,
        [FromQuery] string? commitmentStatus = null,
        [FromQuery] string? orderNo = null,
        [FromQuery] string? supplyDocumentNo = null,
        [FromQuery] string? demandFactoryCode = null,     // P07 H1：逗号多值
        [FromQuery] string? supplyFactoryCode = null,     // P07 H1：逗号多值
        [FromQuery] string? supplyDocumentType = null,    // P07 H3：逗号多值（现库列全 NULL，见裁决函）
        [FromQuery] string? supplyWarehouseCode = null,   // P07-R9
        [FromQuery] string? supplySourceKey = null,       // P07-R13
        [FromQuery] string? rootOrderIds = null,   // P07 v1.5 Q6：根订单 Id 逗号列表（批量需求口径）
        [FromQuery] long? rootOrderId = null,
        [FromQuery] string? lateState = null,   // P08-Q1：晚到三态逗号多值（count **三态全支持**）
        CancellationToken cancellationToken = default)
    {
        try
        {
            var scope = await _dataScopeService.ResolveScopeAsync(GetCurrentUserId(), cancellationToken);
            var allowedFactories = scope.GetValues(DataScopeTypes.Factory);

            var total = await _service.CountAsync(
                planVersionId, materialCode, supplyType, commitmentStatus,
                orderNo: orderNo, supplyDocumentNo: supplyDocumentNo, rootOrderId: rootOrderId,
                demandFactoryCode: demandFactoryCode, supplyFactoryCode: supplyFactoryCode,
                supplyDocumentType: supplyDocumentType,
                supplyWarehouseCode: supplyWarehouseCode, supplySourceKey: supplySourceKey, rootOrderIds: rootOrderIds,
                ct: cancellationToken, allowedFactories: allowedFactories, lateState: lateState);

            return ApiResponse<PeggingTraceCountDto>.Success(new PeggingTraceCountDto { Total = total });
        }
        catch (ArgumentException ex)
        {
            return ApiResponse<PeggingTraceCountDto>.Fail(400, ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to count pegging trace");
            return ApiResponse<PeggingTraceCountDto>.Fail(500, $"Query failed: {ex.Message}");
        }
    }

    /// <summary>
    /// **P07-R13（11-30/12-01 4号位件）：供给清单服务端归组**。
    /// `GET /api/pegging-trace/supplies?planVersionId=&lt;与列表同源的全部筛选参数&gt;&amp;take=`
    /// 一行＝一个供给来源（身份＝`DOC:类型|厂|单号` 或 `MAT:类型|厂|物料`，与列表行 `supplySourceKey` **同一表达式**），
    /// 给：覆盖物料集合／被承接量合计／承接笔数／需求条数／顶层订单数（SO·PI 分列）／最早可用时间／承诺性集合／跨厂标。
    /// 与列表**同一 WHERE**（筛选参数全同源）⇒ 来源集合覆盖筛选后全部来源，不再是前端窗口子集。
    /// ⚠ `allocatedQtySum` 是**已被承接的量**，不是该来源的可用量（供给侧可用量口径待 0 裁）。
    /// </summary>
    [HttpGet("supplies")]
    public async Task<ApiResponse<PeggingSupplyGroupResultDto>> QuerySupplies(
        [FromQuery] int planVersionId,
        [FromQuery] string? materialCode = null,
        [FromQuery] string? supplyType = null,
        [FromQuery] string? commitmentStatus = null,
        [FromQuery] string? orderNo = null,
        [FromQuery] string? supplyDocumentNo = null,
        [FromQuery] string? demandFactoryCode = null,
        [FromQuery] string? supplyFactoryCode = null,
        [FromQuery] string? supplyDocumentType = null,
        [FromQuery] string? supplyWarehouseCode = null,
        [FromQuery] string? supplySourceKey = null,
        [FromQuery] string? rootOrderIds = null,   // P07 v1.5 Q6：根订单 Id 逗号列表（批量需求口径）
        [FromQuery] long? rootOrderId = null,
        [FromQuery] int skip = 0,
        [FromQuery] int take = 200,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var scope = await _dataScopeService.ResolveScopeAsync(GetCurrentUserId(), cancellationToken);
            var allowedFactories = scope.GetValues(DataScopeTypes.Factory);

            var result = await _service.QuerySuppliesAsync(
                planVersionId: planVersionId, materialCode: materialCode, supplyType: supplyType,
                commitmentStatus: commitmentStatus, orderNo: orderNo, supplyDocumentNo: supplyDocumentNo,
                demandFactoryCode: demandFactoryCode, supplyFactoryCode: supplyFactoryCode,
                supplyDocumentType: supplyDocumentType,
                supplyWarehouseCode: supplyWarehouseCode, supplySourceKey: supplySourceKey, rootOrderIds: rootOrderIds,
                rootOrderId: rootOrderId, skip: skip, take: take,
                ct: cancellationToken, allowedFactories: allowedFactories);
            return ApiResponse<PeggingSupplyGroupResultDto>.Success(result);
        }
        catch (ArgumentException ex)
        {
            return ApiResponse<PeggingSupplyGroupResultDto>.Fail(400, ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to query supply groups");
            return ApiResponse<PeggingSupplyGroupResultDto>.Fail(500, $"Query failed: {ex.Message}");
        }
    }

    /// <summary>P07-R13：来源总数（与 `supplies` 同一 WHERE 与同一来源身份表达式）。</summary>
    [HttpGet("supplies/count")]
    public async Task<ApiResponse<PeggingTraceCountDto>> CountSupplies(
        [FromQuery] int planVersionId,
        [FromQuery] string? materialCode = null,
        [FromQuery] string? supplyType = null,
        [FromQuery] string? commitmentStatus = null,
        [FromQuery] string? orderNo = null,
        [FromQuery] string? supplyDocumentNo = null,
        [FromQuery] string? demandFactoryCode = null,
        [FromQuery] string? supplyFactoryCode = null,
        [FromQuery] string? supplyDocumentType = null,
        [FromQuery] string? supplyWarehouseCode = null,
        [FromQuery] string? supplySourceKey = null,
        [FromQuery] string? rootOrderIds = null,   // P07 v1.5 Q6：根订单 Id 逗号列表（批量需求口径）
        [FromQuery] long? rootOrderId = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var scope = await _dataScopeService.ResolveScopeAsync(GetCurrentUserId(), cancellationToken);
            var allowedFactories = scope.GetValues(DataScopeTypes.Factory);

            var total = await _service.CountSuppliesAsync(
                planVersionId: planVersionId, materialCode: materialCode, supplyType: supplyType,
                commitmentStatus: commitmentStatus, orderNo: orderNo, supplyDocumentNo: supplyDocumentNo,
                demandFactoryCode: demandFactoryCode, supplyFactoryCode: supplyFactoryCode,
                supplyDocumentType: supplyDocumentType,
                supplyWarehouseCode: supplyWarehouseCode, supplySourceKey: supplySourceKey, rootOrderIds: rootOrderIds,
                rootOrderId: rootOrderId, ct: cancellationToken, allowedFactories: allowedFactories);
            return ApiResponse<PeggingTraceCountDto>.Success(new PeggingTraceCountDto { Total = total });
        }
        catch (ArgumentException ex)
        {
            return ApiResponse<PeggingTraceCountDto>.Fail(400, ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to count supply groups");
            return ApiResponse<PeggingTraceCountDto>.Fail(500, $"Query failed: {ex.Message}");
        }
    }

    /// <summary>
    /// **P07-R21-③（12-01 v1.4）：需求级读面**——`GET /api/pegging-trace/demands?&lt;与列表同源筛选参数&gt;`
    /// 一行＝一个「根订单 × 物料」需求：`demandQty`(=MAX，不可求和)、`allocatedQtySum`、`gapQty`(=MAX−Σ，组级)、
    /// `allocationCount`、`coverageComplete=true`（全 PV 同条件聚合，非窗口截断）。
    /// ⚠ **零承接的需求不在此面**（PSA 只有已分配行）；需求全域需 0 号位 先裁 Demand 实体。
    /// </summary>
    [HttpGet("demands")]
    public async Task<ApiResponse<PeggingDemandLedgerResultDto>> QueryDemands(
        [FromQuery] int planVersionId,
        [FromQuery] string? materialCode = null,
        [FromQuery] string? supplyType = null,
        [FromQuery] string? commitmentStatus = null,
        [FromQuery] string? orderNo = null,
        [FromQuery] string? supplyDocumentNo = null,
        [FromQuery] string? demandFactoryCode = null,
        [FromQuery] string? supplyFactoryCode = null,
        [FromQuery] string? supplyDocumentType = null,
        [FromQuery] string? supplyWarehouseCode = null,
        [FromQuery] string? supplySourceKey = null,
        [FromQuery] string? rootOrderIds = null,   // P07 v1.5 Q6：根订单 Id 逗号列表（批量需求口径）
        [FromQuery] long? rootOrderId = null,
        [FromQuery] int skip = 0,
        [FromQuery] int take = 200,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var scope = await _dataScopeService.ResolveScopeAsync(GetCurrentUserId(), cancellationToken);
            var allowedFactories = scope.GetValues(DataScopeTypes.Factory);
            var result = await _service.QueryDemandsAsync(
                planVersionId: planVersionId, materialCode: materialCode, supplyType: supplyType,
                commitmentStatus: commitmentStatus, orderNo: orderNo, supplyDocumentNo: supplyDocumentNo,
                demandFactoryCode: demandFactoryCode, supplyFactoryCode: supplyFactoryCode,
                supplyDocumentType: supplyDocumentType,
                supplyWarehouseCode: supplyWarehouseCode, supplySourceKey: supplySourceKey, rootOrderIds: rootOrderIds,
                rootOrderId: rootOrderId, skip: skip, take: take,
                ct: cancellationToken, allowedFactories: allowedFactories);
            return ApiResponse<PeggingDemandLedgerResultDto>.Success(result);
        }
        catch (ArgumentException ex)
        {
            return ApiResponse<PeggingDemandLedgerResultDto>.Fail(400, ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to query demand ledger");
            return ApiResponse<PeggingDemandLedgerResultDto>.Fail(500, $"Query failed: {ex.Message}");
        }
    }

    /// <summary>
    /// **P07-R18（12-01 v1.3）：物料候选**——`GET /api/pegging-trace/materials?search=&amp;limit=`
    /// 编码＋品名＋单位，模糊匹配，`limit≤200`；类级权限 `aps.plan.view`（与 P07 同）。只读、不落值。
    /// </summary>
    [HttpGet("materials")]
    public async Task<ApiResponse<List<MaterialLookupItemDto>>> QueryMaterials(
        [FromQuery] string? search = null,
        [FromQuery] int limit = 50,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await _service.QueryMaterialsAsync(search, limit, cancellationToken);
            return ApiResponse<List<MaterialLookupItemDto>>.Success(result);
        }
        catch (ArgumentException ex)
        {
            return ApiResponse<List<MaterialLookupItemDto>>.Fail(400, ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to query materials for trace filter");
            return ApiResponse<List<MaterialLookupItemDto>>.Fail(500, $"Query failed: {ex.Message}");
        }
    }

    /// <summary>
    /// **P07-R4（11-30 4号位件）：未闭合结果读面（独立表，不并入主列表）**。
    /// `GET /api/pegging-trace/unresolved?planVersionId=&amp;materialCode=&amp;category=&amp;skip=&amp;take=`
    /// 源=`APS_UnresolvedCrossFactorySupplyResult`（只读；22 列，含分类/三量/证据码/承诺性/实际SH·PI 号）；
    /// 数据范围=**目标厂**（`TargetFactoryId → Factory.Code` IN 授权集，空集 fail-closed）。
    /// 实测：7 PV 共 2,165 行、分类唯一 `SH_MISSING`、承诺性 `NOT_COMMITTED`；**PV 999679 = 0 行（明确零）**。
    /// </summary>
    [HttpGet("unresolved")]
    public async Task<ApiResponse<List<UnresolvedSupplyResultDto>>> QueryUnresolved(
        [FromQuery] int planVersionId,
        [FromQuery] string? materialCode = null,
        [FromQuery] string? category = null,
        [FromQuery] int skip = 0,
        [FromQuery] int take = 100,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var scope = await _dataScopeService.ResolveScopeAsync(GetCurrentUserId(), cancellationToken);
            var allowedFactories = scope.GetValues(DataScopeTypes.Factory);

            var result = await _service.QueryUnresolvedAsync(
                planVersionId, materialCode, category, skip, take, cancellationToken, allowedFactories);
            return ApiResponse<List<UnresolvedSupplyResultDto>>.Success(result);
        }
        catch (ArgumentException ex)
        {
            return ApiResponse<List<UnresolvedSupplyResultDto>>.Fail(400, ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to query unresolved supply results");
            return ApiResponse<List<UnresolvedSupplyResultDto>>.Fail(500, $"Query failed: {ex.Message}");
        }
    }

    /// <summary>P07-R4：未闭合结果总数（与 <see cref="QueryUnresolved"/> 同名同义参数、同一 WHERE）。</summary>
    [HttpGet("unresolved/count")]
    public async Task<ApiResponse<PeggingTraceCountDto>> CountUnresolved(
        [FromQuery] int planVersionId,
        [FromQuery] string? materialCode = null,
        [FromQuery] string? category = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var scope = await _dataScopeService.ResolveScopeAsync(GetCurrentUserId(), cancellationToken);
            var allowedFactories = scope.GetValues(DataScopeTypes.Factory);

            var total = await _service.CountUnresolvedAsync(
                planVersionId, materialCode, category, cancellationToken, allowedFactories);
            return ApiResponse<PeggingTraceCountDto>.Success(new PeggingTraceCountDto { Total = total });
        }
        catch (ArgumentException ex)
        {
            return ApiResponse<PeggingTraceCountDto>.Fail(400, ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to count unresolved supply results");
            return ApiResponse<PeggingTraceCountDto>.Fail(500, $"Query failed: {ex.Message}");
        }
    }

    /// <summary>
    /// 按订单查询Pegging分配（11-14：补数据范围收窄，同列表单源——此前按 orderId 可绕 Scope）。
    /// </summary>
    [HttpGet("order/{orderId:long}")]
    public async Task<ApiResponse<List<PeggingTraceDto>>> QueryByOrder(
        long orderId,
        [FromQuery] int planVersionId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var scope = await _dataScopeService.ResolveScopeAsync(GetCurrentUserId(), cancellationToken);
            var allowedFactories = scope.GetValues(DataScopeTypes.Factory);

            var result = await _service.QueryByOrderAsync(planVersionId, orderId, cancellationToken, allowedFactories);
            return ApiResponse<List<PeggingTraceDto>>.Success(result);
        }
        catch (ArgumentException ex)
        {
            return ApiResponse<List<PeggingTraceDto>>.Fail(400, ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to query pegging trace by order");
            return ApiResponse<List<PeggingTraceDto>>.Fail(500, $"Query failed: {ex.Message}");
        }
    }

    /// <summary>
    /// 查询Pegging Trace汇总（**R2.4，11-14 裁定：收进数据范围**——与列表/计数同谓词，
    /// 受限账号不再看到全厂总数；前端"当前计划版本的全部笔数"文案改"当前账号可见笔数"）。
    /// </summary>
    [HttpGet("summary")]
    public async Task<ApiResponse<PeggingTraceSummaryDto>> GetSummary(
        [FromQuery] int planVersionId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var scope = await _dataScopeService.ResolveScopeAsync(GetCurrentUserId(), cancellationToken);
            var allowedFactories = scope.GetValues(DataScopeTypes.Factory);

            var result = await _service.GetSummaryAsync(planVersionId, cancellationToken, allowedFactories);
            return ApiResponse<PeggingTraceSummaryDto>.Success(result);
        }
        catch (ArgumentException ex)
        {
            return ApiResponse<PeggingTraceSummaryDto>.Fail(400, ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get pegging trace summary");
            return ApiResponse<PeggingTraceSummaryDto>.Fail(500, $"Query failed: {ex.Message}");
        }
    }
}
