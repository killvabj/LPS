using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using LPS.APS.Core.Dto;

namespace LPS.APS.Application.Services;

/// <summary>
/// **Solve 输入摘要**（A34 `InputDigest CHAR(64)`）。
///
/// <para><b>要求出处</b>：0号位 2026-11-24 裁决 v1.2 §3.1「`InputDigest` 可空但新 Run 应输出统一摘要」；
/// G4 07 v5.1.18 §A34「`InputDigest CHAR(64) NULL` 允许历史兼容，<b>新 Run 应与同次 Solve DTO 摘要一致</b>」。</para>
///
/// <para><b>为什么不是「把 DTO 整个 JSON 序列化再哈希」</b>：真实域 DTO 体积巨大（1号位 自报 FRL 约 1.6GB、
/// CYL 约 2.36GB），逐字节序列化＋哈希会在每个域多做一次全量拷贝与 GC 峰值，且集合顺序未必稳定
/// （不同构建路径会产生不同序）。⇒ 本摘要取**业务决定量**的规范化投影：
/// 身份键、时间窗口、每条需求的量与阈值、每条链绑定、以及各巨型集合的**条数**。
/// 它证明的是「这一行结果出自这一次求解输入」，而不是「逐字节等于某个 DTO 序列化产物」——
/// 后者在本系统里既没有可比对象，也没有第二方会独立产生同一字节流。</para>
///
/// <para><b>确定性</b>：所有集合按业务键 ordinal 排序；时间用 invariant round-trip（`O`）格式；
/// 小数用 invariant 4 位；分隔符用 `\n` 与 `\u001f`（不会出现在业务键里）。同输入必得同摘要。</para>
///
/// <para><b>不做的事</b>：不写库、不抛业务异常、不改变任何输入；只读。</para>
/// </summary>
public static class SolveRequestDigest
{
    private const string FieldSep = "\u001f";

    /// <summary>计算摘要（SHA-256，大写 64 位十六进制，直接落 `CHAR(64)`）。</summary>
    public static string Compute(DomainSolveRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var sb = new StringBuilder(1024);

        // ── ① 求解窗口与身份 ──────────────────────────────────────────────
        sb.Append("RUN").Append(FieldSep).Append(request.ScheduleRunId?.ToString(CultureInfo.InvariantCulture) ?? "-").Append('\n');
        sb.Append("PV").Append(FieldSep).Append(request.PlanVersionId.ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("DOMAIN").Append(FieldSep).Append(request.DomainKey ?? string.Empty).Append('\n');
        sb.Append("CUTOFF").Append(FieldSep).Append(Fmt(request.DataCutoffTime)).Append('\n');
        sb.Append("WINDOW").Append(FieldSep).Append(Fmt(request.PlanningStart)).Append(FieldSep).Append(Fmt(request.PlanningEnd)).Append('\n');

        // ── ② 需求（A34 结果对着的就是这些需求）：每需求一行，按键定序 ────────
        foreach (var d in (request.LogicalProductionDemands ?? Array.Empty<LogicalProductionDemand>())
                     .Where(d => d is not null)
                     .OrderBy(d => d.LogicalDemandKey, StringComparer.Ordinal)
                     .ThenBy(d => d.AllocationSequence))
        {
            sb.Append("D").Append(FieldSep)
              .Append(d.LogicalDemandKey).Append(FieldSep)
              .Append(d.MaterialId.ToString(CultureInfo.InvariantCulture)).Append(FieldSep)
              .Append(d.FactoryId.ToString(CultureInfo.InvariantCulture)).Append(FieldSep)
              .Append(d.StartStageCode ?? string.Empty).Append(FieldSep)
              .Append(d.RequiredStageCode ?? string.Empty).Append(FieldSep)
              .Append(Fmt(d.NetOutputQty)).Append(FieldSep)
              .Append(Fmt(d.PlannedProcessQty)).Append(FieldSep)
              .Append(d.AllocationSequence.ToString(CultureInfo.InvariantCulture)).Append(FieldSep)
              .Append(d.ProductionInstructionNo ?? string.Empty).Append(FieldSep)
              .Append(Fmt(d.RequiredAvailableTime)).Append('\n');
        }

        // ── ③ 链绑定（决定 1号位 选哪条链）：键与状态都必须进摘要 ─────────────
        foreach (var b in (request.DemandStageChainBindings ?? Array.Empty<DemandStageChainBinding>())
                     .Where(b => b is not null)
                     .OrderBy(b => b.LogicalDemandKey, StringComparer.Ordinal)
                     .ThenBy(b => b.BindingKey, StringComparer.Ordinal))
        {
            sb.Append("B").Append(FieldSep)
              .Append(b.LogicalDemandKey).Append(FieldSep)
              .Append(b.BindingKey ?? string.Empty).Append(FieldSep)
              .Append(b.ChainRefId ?? string.Empty).Append(FieldSep)
              .Append(b.Status ?? string.Empty).Append(FieldSep)
              .Append(b.StageScopeType ?? string.Empty).Append(FieldSep)
              .Append(b.ResolvedBOMNO ?? string.Empty).Append(FieldSep)
              .Append(b.RepWorksetId?.ToString(CultureInfo.InvariantCulture) ?? "-").Append(FieldSep)
              .Append(b.ParentMaterialCode ?? string.Empty).Append('\n');
        }

        // ── ④ 链目录（同一签名可能被多个需求共享，按 RefId 定序）───────────────
        foreach (var c in (request.StageChainDefinitions ?? Array.Empty<StageChainDefinition>())
                     .Where(c => c is not null)
                     .OrderBy(c => c.ChainRefId, StringComparer.Ordinal))
        {
            sb.Append("C").Append(FieldSep)
              .Append(c.ChainRefId ?? string.Empty).Append(FieldSep)
              .Append(c.StageScopeType ?? string.Empty).Append(FieldSep)
              .Append(c.ChainSignature ?? string.Empty).Append('\n');
        }

        // ── ⑤ 巨型集合只取条数（进摘要只为「换了输入」可察觉，不做逐条哈希）──
        sb.Append("N_DEMANDS").Append(FieldSep).Append(request.LogicalProductionDemands?.Count ?? 0).Append('\n');
        sb.Append("N_BINDINGS").Append(FieldSep).Append(request.DemandStageChainBindings?.Count ?? 0).Append('\n');
        sb.Append("N_CHAINS").Append(FieldSep).Append(request.StageChainDefinitions?.Count ?? 0).Append('\n');
        sb.Append("N_LINKS").Append(FieldSep).Append(request.MaterialRequirementLinks?.Count ?? 0).Append('\n');
        sb.Append("N_ROUTING_OPS").Append(FieldSep).Append(request.RoutingOperations?.Count ?? 0).Append('\n');
        sb.Append("N_ROUTING_DEPS").Append(FieldSep).Append(request.RoutingDependencies?.Count ?? 0).Append('\n');
        sb.Append("N_STAGE_LT").Append(FieldSep).Append(request.StageLeadTimes?.Count ?? 0).Append('\n');
        sb.Append("N_STAGE_QTY").Append(FieldSep).Append(request.StageProcessQuantities?.Count ?? 0).Append('\n');
        sb.Append("N_RESOURCES").Append(FieldSep).Append(request.Resources?.Count ?? 0).Append('\n');
        sb.Append("N_CAL_SLOTS").Append(FieldSep).Append(request.CalendarSlots?.Count ?? 0).Append('\n');
        sb.Append("N_WORK_WIN").Append(FieldSep).Append(request.DepartmentWorkWindows?.Count ?? 0).Append('\n');
        sb.Append("N_MAT_CONSTRAINTS").Append(FieldSep).Append(request.MaterialConstraints?.Count ?? 0).Append('\n');
        sb.Append("N_EXEC_CONSTRAINTS").Append(FieldSep).Append(request.ExecutionConstraints?.Count ?? 0).Append('\n');
        sb.Append("N_PI_REMAIN").Append(FieldSep).Append(request.PiRemainingFacts?.Count ?? 0).Append('\n');
        sb.Append("N_PI_BASELINE").Append(FieldSep).Append(request.PiStageQuantityBaselines?.Count ?? 0).Append('\n');
        sb.Append("N_PROC_EST").Append(FieldSep).Append(request.ProcessEstimates?.Count ?? 0).Append('\n');

        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(bytes);   // 大写 64 位，正好 CHAR(64)
    }

    private static string Fmt(DateTime value)
        => value == default ? "-" : value.ToString("O", CultureInfo.InvariantCulture);

    private static string Fmt(DateTime? value)
        => value.HasValue ? Fmt(value.Value) : "-";

    private static string Fmt(decimal value)
        => value.ToString("0.0000", CultureInfo.InvariantCulture);
}
