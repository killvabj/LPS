using LPS.APS.Core.Entities.APS;

namespace LPS.APS.Application.Services;

/// <summary>
/// **加工 A/B 的 PathId 反推**（2026-12-03）：用 MES 工单的 `TechProcessNum`（工序码串）
/// 的**码前缀**定位路由 Path，不再比较整串工序码。
///
/// <para><b>为什么</b>：加工/铸造路由码遵循 <c>{工艺族字母}{PathId}{两位工序号}</c>
/// （<c>J</c>=机加工、<c>S</c>=模具、<c>Y</c>=锻造；J 系全库 922,322/922,379 = 99.994%），
/// 如 <c>J101</c>→Path1、<c>J1101</c>→Path11、<c>S201</c>→Path2。工单与视图在同一 Path 内可能出现工序码差异
/// （如工单 <c>J103</c>、视图 <c>J102</c>，NC 工序合并口径不同），但**路径本身可由前缀唯一确定**。</para>
///
/// <para><b>边界</b>：只看工序码前缀，**不比较路线名/工序名称串**。
/// ① 字段为空 ⇒ 返回 null（调用方走 RouteCode；加工行实测无空值）；
/// ② 工单码前缀不一致（如 <c>J101,J201</c>）⇒ null，不猜；
/// ③ 族字母后不是数字（<c>JA02</c>）或三位工序号（<c>J1001</c> 得 J10）⇒ 按约定解析失败 ⇒ null；
/// ④ 该物料路由里没有「同族字母+路径号」的工序（如 J1 对应 Path1 整条缺失）⇒ null，
///    缺路径由数据侧补，不造路径。</para>
/// </summary>
public static class MachiningPathResolver
{
    /// <summary>
    /// 尝试从工单工序码串反推 PathId。
    /// </summary>
    /// <param name="techProcessNum">MES 工单的工序码串（如 <c>J101,J103,J104</c>）。</param>
    /// <param name="routingRows">该物料的有效路由行（只用 PathId/OperationCode 做存在性校验）。</param>
    public static int? ResolvePathId(
        string? techProcessNum,
        IReadOnlyList<RoutingOperation>? routingRows)
    {
        if (string.IsNullOrWhiteSpace(techProcessNum) || routingRows is null || routingRows.Count == 0)
            return null;

        var codes = techProcessNum
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(c => c.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (codes.Count == 0) return null;

        var prefixes = codes
            .Select(CodePrefix)
            .Where(p => p is not null)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        // 前缀必须唯一：混合前缀（J101 + J201）说明工单跨了多条 Path，不猜。
        if (prefixes.Count != 1) return null;
        var prefix = prefixes[0]!;
        if (!TryParsePathNumber(prefix, out var pathNo)) return null;

        // 唯一校验：该物料路由里必须真有「同一族字母+路径号」的工序。
        // 例如工单 J101 只能落在有 J1xx 行的 Path1 上；J1001 解析成 J10 时若路由无 J10x 行则拒绝。
        // 路线名/工序名称串、Stage 一律不参与判定（同名路线、不同叫法、跨厂挂法都不影响路径号）。
        return routingRows.Any(r =>
                r.PathId == pathNo
                && string.Equals(CodePrefix(r.OperationCode), prefix, StringComparison.Ordinal))
            ? pathNo
            : (int?)null;
    }

    /// <summary>
    /// 取工序码前缀：<c>J101</c>→<c>J1</c>、<c>J1101</c>→<c>J11</c>、<c>y101</c>→<c>Y1</c>；
    /// 长度不足 4 或首字符不是字母返回 null；族字母统一大写（MES 工单存在小写 <c>y101</c>）。
    /// </summary>
    internal static string? CodePrefix(string? operationCode)
    {
        if (string.IsNullOrWhiteSpace(operationCode)) return null;
        var code = operationCode.Trim();
        if (code.Length < 4 || !char.IsAsciiLetter(code[0])) return null;
        return code[..^2].ToUpperInvariant();
    }

    /// <summary>把 <c>J1</c>→1、<c>J11</c>→11、<c>Y2</c>→2；族字母后不是数字（<c>JA</c>）返回 false。</summary>
    internal static bool TryParsePathNumber(string prefix, out int pathNo)
    {
        pathNo = 0;
        if (prefix.Length < 2 || !char.IsAsciiLetter(prefix[0])) return false;
        return int.TryParse(prefix[1..], out pathNo) && pathNo > 0;
    }
}
