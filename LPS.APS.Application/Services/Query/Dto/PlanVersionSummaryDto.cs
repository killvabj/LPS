namespace LPS.APS.Application.Services.Query.Dto;

/// <summary>
/// 计划版本摘要（用于前端版本下拉选择）
/// </summary>
public class PlanVersionSummaryDto
{
    public int Id { get; set; }
    public string VersionCode { get; set; } = string.Empty;
    public string VersionCategory { get; set; } = string.Empty;
    public string? DomainKey { get; set; }
    public DateTime PlanHorizonStart { get; set; }
    public DateTime PlanHorizonEnd { get; set; }
    public string Status { get; set; } = string.Empty;

    /// <summary>
    /// R5（11-12 4号位件）：本行是**其域内当前生效版本**（=Status='ACTIVE'；
    /// `UQ_PlanVersion_OneActivePerDomain` 保证每域至多一条，无需再按 ActivatedAt 去重）。
    /// 语义是"按域各有一条默认"——**不存在全局唯一 isDefault**（11 域并存是常态），
    /// 跨域账号取页面默认时请用「isDefault 行中 ActivatedAt 最新者」。JSON: isDefault。
    /// </summary>
    public bool IsDefault { get; set; }

    public DateTime? ComputedAt { get; set; }
    public int? TotalTasks { get; set; }
    public int? SourceScheduleRunId { get; set; }
    public DateTime? ActivatedAt { get; set; }
    /// <summary>失败原因——**12-11 P10-R3 裁 B：版本层不提供**（键保留恒 null=缺键）。
    /// 分工：Run 层=`runs.errorMessage`；域级失败/阻断事实=`domain-status.reason/reasonCode`（G8）。
    /// 理由：一 Run 多域多 PV，PV 级重复列=同一事实多本账＋需未授权 DDL；**禁把 Run errorMessage 复制到版本行冒充版本原因**。
    /// 若 0/2 后续裁 A（补列），本键填充、既有键零变更。</summary>
    public string? ErrorMessage { get; set; }
    public DateTime CreatedAt { get; set; }

    /// <summary>
    /// 基线版本号指向（v1.2 §四 G9；U13 确认可追溯）
    /// 取值规则：仅 CANDIDATE/ARCHIVED 可能有值；ACTIVE/BUILDING/FAILED 必为 null
    /// 推算逻辑：同 DomainKey、Status=ARCHIVED 且 ActivatedAt ≤ 当前版本 CreatedAt 的最新一条
    /// </summary>
    public int? BasePlanVersionId { get; set; }

    /// <summary>数据截止时刻（冻结 01 §77A 第6项；源=来源 ScheduleRun.DataCutoffTime；无来源 Run ⇒ null 缺键）。JSON: dataCutoffTime</summary>
    public DateTime? DataCutoffTime { get; set; }

    /// <summary>触发方式·批型（FULL_SCHEDULE / MANUAL_RESCHEDULE / …，来源 Run.RunType）。JSON: runType</summary>
    public string? RunType { get; set; }

    /// <summary>触发注记（ScheduleRun.TriggeredBy，如 "夜间调度"/"2号位-落库性能对照测量"）。JSON: triggeredBy</summary>
    public string? TriggeredBy { get; set; }
}
