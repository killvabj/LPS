using System.Data;
using LPS.APS.Engine.Data;

namespace LPS.APS.BusinessRules.Services;

/// <summary>
/// **计划版本可见性门**（Owner 2026-12-02 裁定"跑批过程中读到的半成品 PV 不允许展示"；状态边界照 0号位 方案件 §5.1）。
///
/// <para>规则（**只作用于读侧，不碰任何写路径**）：</para>
/// <list type="bullet">
///   <item><c>ACTIVE</c> / <c>ARCHIVED</c> ⇒ 可读；</item>
///   <item><c>BUILDING</c> / <c>Computing</c> / <c>CANDIDATE</c>（授权合同未定前 **fail-closed**）/ <c>FAILED</c> / 未识别状态 ⇒ 不可读；</item>
///   <item>版本**不存在** ⇒ 本门不拦（保持各端点原有 <c>versionExists</c> / 空结果语义，避免把"没有这个版本"误报成"正在生成"）。</item>
/// </list>
///
/// <para><b>为什么不是"每条 SQL 前面加一句 Status 判断"就够了</b>：门查状态与随后业务查询是两条语句（RCSI 语句级快照）。
/// 本系统的状态迁移只有 <c>BUILDING→Computing→CANDIDATE→ACTIVE→ARCHIVED</c> 与 <c>→FAILED</c>，
/// **不存在"可读→不可读"的迁移**（ACTIVE→ARCHIVED 仍是可读），因此这道门的竞态方向良性：
/// 最坏情况是"刚好变可读时多挡一次"，用户重试即可。若将来出现可读→不可读迁移，必须改为与业务查询同一短 SNAPSHOT 事务。</para>
///
/// <para><b>必须走池化轻入口</b>（<c>QueryFirstOrDefaultPooledAsync</c>）：门是每次请求都要跑的单行点查，
/// 若走原 <c>GetConnectionAsync</c> 会重新排到进程级单连接上，等于把刚拆掉的串行又装回来。</para>
/// </summary>
public sealed class PlanVersionVisibilityGate
{
    private const string StatusSql = "SELECT TOP 1 Status FROM PlanVersion WHERE Id = @Pv";

    private readonly DatabaseConnectionManager _connectionManager;

    public PlanVersionVisibilityGate(DatabaseConnectionManager connectionManager)
        => _connectionManager = connectionManager ?? throw new ArgumentNullException(nameof(connectionManager));

    /// <summary>ACTIVE / ARCHIVED 可读；其余（含 CANDIDATE，待 3号位 授权合同）一律不可读。</summary>
    public static bool IsReadableStatus(string? status)
        => status is not null
           && (status.Equals("ACTIVE", StringComparison.OrdinalIgnoreCase)
               || status.Equals("ARCHIVED", StringComparison.OrdinalIgnoreCase));

    /// <summary>不可读状态 → 用户可见原因（中性表述，不解释内部流程）。</summary>
    public static string BlockReasonFor(string status)
        => status.ToUpperInvariant() switch
        {
            "BUILDING"  => "计划版本正在生成（BUILDING），暂不可查看",
            "COMPUTING" => "计划版本正在计算（Computing），暂不可查看",
            "CANDIDATE" => "计划版本为候选版本（CANDIDATE），当前不可查看",
            "FAILED"    => "计划版本已失败（FAILED），不可作为有效计划查看",
            _           => $"计划版本状态未识别（{status}），暂不可查看"
        };

    /// <summary>
    /// 查该版本是否可读。<c>Readable=true</c> 且 <c>Status=null</c> 表示"版本不存在"，由调用方按原语义处理。
    /// </summary>
    public async Task<(bool Readable, string? Status, string? BlockReason)> CheckAsync(int planVersionId)
    {
        if (planVersionId <= 0)
            return (true, null, null);

        var row = await _connectionManager.QueryFirstOrDefaultPooledAsync<PlanVersionStatusRow>(
            StatusSql, new { Pv = planVersionId }, CommandType.Text, DatabaseId.APS, commandTimeout: 10);

        if (row is null)
            return (true, null, null);   // 版本不存在：交给各端点原有 versionExists / 空结果语义

        var status = row.Status?.Trim() ?? string.Empty;
        return IsReadableStatus(status)
            ? (true, status, null)
            : (false, status, BlockReasonFor(status));
    }

    private sealed class PlanVersionStatusRow
    {
        public string? Status { get; set; }
    }
}
