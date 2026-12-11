using LPS.APS.Application.Services.Query.Dto;

namespace LPS.APS.Application.Services.Query;

/// <summary>
/// 排程结果查询服务（3号位接口域职责 — §阶段5.3/第八部分场景1）
///
/// 用途：供 4号位前端甘特图拉取排程结果，不触碰推演期的内存沙盘
/// 数据来源：已落盘的 APS_Production 库（PlanVersion + Task + Resource + Order + Material）
///
/// F-G4 业务范围过滤：所有方法以 <paramref name="userId"/> 为入口，实现内部经 IDataScopeService 解析有效范围：
///   - 版本列表按 Domain/Factory 维度过滤（DomainKey）；
///   - 单版本读取按 DomainKey 做范围校验（越权返回空/视为不存在）；
///   - Global 放行；无任何范围拒绝全部（安全默认）。
///
/// V1 范围：
///   - 版本列表（供前端切换查看）
///   - 甘特图数据（按 PlanVersionId 返回 Task + Resource 明细）
///   - 排程概要（KPI：已排/未排/延期计数）
///   - 候选对比（candidate vs base 两个版本间的 Task 变化，v1.2 §三 H1）
///
/// V2 扩展点（预留接口但暂不实现）：
///   - 战报查询（ExplainTrace）
///   - 局部重排触发
/// </summary>
public interface IScheduleQueryService
{
    /// <summary>
    /// 获取计划版本列表（最新优先，按当前用户业务范围过滤）。
    /// R5（11-12 4号位件）：行内新增 `isDefault`——该行是其**域内当前生效版本**（ACTIVE，
    /// UQ_PlanVersion_OneActivePerDomain 保证每域至多一条）；全局无单一"当前生效"，跨域用户请从 isDefault 行中取 ActivatedAt 最新者作页面默认。
    /// </summary>
    Task<IReadOnlyList<PlanVersionSummaryDto>> GetVersionsAsync(
        int userId,
        int take = 30,
        CancellationToken cancellationToken = default,
        // 12-11 P10-R1（4号位件）：过滤+分页真正生效；take 超限夹 200 不回落默认。
        string? domainKey = null,
        string? status = null,
        int? sourceScheduleRunId = null,
        int page = 0,
        int pageSize = 0);

    /// <summary>12-11 P10-R1 方案 B：按 Run 取该批产生的版本（含 dataCutoffTime；不受 take 上限；域范围 fail-closed）。</summary>
    Task<IReadOnlyList<PlanVersionSummaryDto>> GetVersionsByRunAsync(
        int userId, int runId, CancellationToken cancellationToken = default);

    /// <summary>
    /// 与 <see cref="GetVersionsAsync"/> 同 WHERE（ArchivedAt IS NULL + 同范围收窄）的**全量条数**（R5：
    /// 供 X-Total-Count 响应头，避免 TOP take 静默截断；空域授权 fail-closed=0）。
    /// </summary>
    Task<int> CountVersionsAsync(
        int userId,
        CancellationToken cancellationToken = default,
        // 12-11 R1：与列表同筛选口径计数（X-Total-Count 随 filter 变，不再恒全库）。
        string? domainKey = null,
        string? status = null,
        int? sourceScheduleRunId = null);

    /// <summary>
    /// 获取指定计划版本的甘特图数据（越权返回空，ScopeDenied=true）。
    /// 冻结 05:1013 要求「Gantt按时间窗/资源加载」，故支持可选时间窗与资源过滤。
    /// ⚠ 10-29 分页契约（4号位 三步走·第 1 步）：<b>任务条单次上限恒存在</b>——
    /// 不传 limit 亦按默认 8,000 截断返回（hasMore/totalTasks 显式声明），「不传=全量」旧语义终结；
    /// 全量导出不属于本端点职责。翻页=游标二元组(归一起始时刻,TaskId)回填（11-06 时间序全序，不漏不重）。
    /// </summary>
    /// <param name="from">时间窗起（含）。按任务区间相交过滤：PlannedEndTime ≥ from；无计划时间的任务始终保留。</param>
    /// <param name="to">时间窗止（含）。PlannedStartTime ≤ to；无计划时间的任务始终保留。</param>
    /// <param name="resourceIds">资源过滤（可选）。空/ null = 不过滤。</param>
    /// <param name="limit">单次任务条上限；null=8,000（缺省），钳制 1..20,000。</param>
    /// <param name="afterResourceId">**已忽略**（11-06 排序改时间序；保留入参纯为软兼容旧前端回传，不要求成套）。</param>
    /// <param name="afterStartAt">游标·排序键1（归一后时刻，NULL 起排传 1753-01-01）。</param>
    /// <param name="afterTaskId">游标·排序键2（Task Id）；有值即翻页。</param>
    Task<GanttDataDto> GetGanttAsync(
        int userId,
        int planVersionId,
        DateTime? from = null,
        DateTime? to = null,
        IReadOnlyList<int>? resourceIds = null,
        IReadOnlyList<int>? departmentIds = null,
        string? orderNo = null,
        int? limit = null,
        int? afterResourceId = null,
        DateTime? afterStartAt = null,
        long? afterTaskId = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// P05 任务清单（11-16 矩阵 A4）：PV 必填，一行=一个 Task.Id；服务端多条件筛选+分页+同式 COUNT。
    /// 窗口/部门范围与甘特**同一套单源件**（GanttWindowPredicate/DepartmentPredicate/WithDepartmentScope）；
    /// 越权=ScopeDenied 位（非空页），PV 不存在=VersionExists=false。非法 sortBy/sortDir ⇒ ArgumentException(真400)。
    /// </summary>
    Task<LPS.APS.Core.Dto.TaskListResultDto> QueryTasksAsync(
        int userId,
        int planVersionId,
        DateTime? from = null,
        DateTime? to = null,
        IReadOnlyList<int>? resourceIds = null,
        IReadOnlyList<string>? stageCodes = null, IReadOnlyList<string>? operationCodes = null,
        IReadOnlyList<int>? departmentIds = null,
        string? keyword = null,
        string? status = null,
        bool? hasWorkOrder = null,
        string? sortBy = null,
        string? sortDir = null,
        int pageIndex = 1,
        int pageSize = 50,
        // R3（12-03）：false ⇒ 不做 COUNT，响应 total=null（页面自显「未提供」；默认 true 行为不变）。
        bool withTotal = true,
        // 12-11 R3.1：true⇒只取计划开始落窗行（默认 false=重叠口径不变，甘特/桶不受影响）。
        bool startWindowOnly = false,
        // 12-11 R1：分类位筛选（REQUIRED/NOT_REQUIRED/INELIGIBLE/UNKNOWN 大写多值；null=不限）。
        IReadOnlyList<string>? mesRequirementCategories = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// P06 单 Task 详情（11-16 矩阵 A5）：Task.Id 入口，份额逐行给全（AllocationTaskShare×同PV [Order] 反查根订单号）。
    /// 越权/不存在均显式位；前后依赖边与 MES 执行事实=本轮未提供（Q-a/Q-d 挂账），不造。
    /// </summary>
    Task<LPS.APS.Core.Dto.TaskDetailResultDto> GetTaskDetailAsync(
        int userId,
        long taskId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// P12 资源负荷三率（11-16 矩阵 A6/A7；0号位 Q-b 已裁公式与 Setup 权威源）：
    /// 一行=设备×业务日；①分子=当日切片 Task 小时、分母=三级继承解析可用小时（**复用 <c>IResourceCalendarService.ResolvePreviewAsync</c> 同一解析件**，不抄第二份）；
    /// ②分母恒 16h（v0.2：休息日不改分母、非真实可用时间）；③=当日计划 Setup/当日 Task 小时——
    /// **Setup 权威=1号位 Solver 落库产物；现无持久列 ⇒ SetupHoursAvailable=false、③按"未具备数据条件"不适用（禁重匹配/禁 Duration 代，Q-b 原文）**。
    /// 零合法可用小时=不适用（禁 0、禁套 8h/全天）。from/to 必填（缺⇒ArgumentException 真400）、窗 ≤31 天；
    /// 设备维度：单次 ≤200（=日历解析件同额），发现路径 `resourceOffset/resourceLimit` 分页（ResourceId 升序）
    /// 并回 `resourceTotal`；显式清单超 200=**fail-soft 截断**（resourcesTruncated=true，不再 400）——12-09 方案甲。
    /// 域/部门 Scope 与甘特同件；越权=ScopeDenied、PV 不存在=VersionExists=false。
    /// </summary>
    Task<LPS.APS.Core.Dto.ResourceLoadResultDto> GetResourceLoadAsync(
        int userId,
        int planVersionId,
        DateTime? from,
        DateTime? to,
        IReadOnlyList<int>? resourceIds = null,
        CancellationToken cancellationToken = default,
        // 12-09 方案甲：设备维度分页（ResourceId 升序）；显式清单超 200=fail-soft 截断不再 400。
        int resourceOffset = 0,
        int resourceLimit = 0);

    /// <summary>
    /// 甘特「资源×时间桶」聚合（三步走·第 2 步，2026-10-30 复函九条定稿）。
    /// 与明细体共用窗口谓词与资源口径；naive 不转时区；钳制归桶+未排桶 ⇒ Σ taskCount ≡ totalTasks。
    /// </summary>
    /// <param name="from">必填（缺 ⇒ InvalidOperationException→真400）。</param>
    /// <param name="to">必填。</param>
    /// <param name="bucket">day|week|month（缺省 day）；行数>50,000 自动降级并回显 bucketWidth/bucketDowngraded。</param>
    /// <param name="resourceIds">重复键写法，同明细体拦截。</param>
    Task<GanttBucketsDto> GetGanttBucketsAsync(
        int userId,
        int planVersionId,
        DateTime? from,
        DateTime? to,
        string? bucket = null,
        IReadOnlyList<int>? resourceIds = null,
        CancellationToken cancellationToken = default);

    /// <summary>获取排程概要 KPI（已排 / 未排 / 延期数；越权返回空）</summary>
    Task<ScheduleSummaryDto> GetSummaryAsync(
        int userId,
        int planVersionId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 候选 vs 基础 计划版本对比复合查询（H1；U10 候选对比页，v1.2 §三）
    /// 校验：两版本不存在抛 KeyNotFoundException（404）；候选状态非 CANDIDATE 抛 InvalidOperationException（400）；越权抛 KeyNotFoundException（404）
    /// 边界：estimatedOnlyCount 归 2号位 返回 null；crossDomain 计数未落盘保守返 0（v1.2 §九-b）；reasons[] 不在 v1.2 返回
    /// </summary>
    Task<CandidateComparisonDto> GetCandidateComparisonAsync(
        int userId,
        int candidatePlanVersionId,
        int basePlanVersionId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 候选运行摘要（E：api/candidate/{candidateId}/summary；candidateId = ScheduleRun.Id）。
    /// 校验：候选 Run 不存在抛 KeyNotFoundException（404）；越权抛 KeyNotFoundException（404）。
    /// </summary>
    Task<CandidateSummaryDto> GetCandidateSummaryAsync(
        int userId,
        int candidateRunId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 候选 vs 基础差异（E：api/candidate/{candidateId}/comparison；最小集字段）。
    /// 校验同摘要；Run 无 BasePlanVersionId 抛 InvalidOperationException（400）。
    /// </summary>
    Task<CandidateDiffDto> GetCandidateDiffAsync(
        int userId,
        int candidateRunId,
        CancellationToken cancellationToken = default);
}
