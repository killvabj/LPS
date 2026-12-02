using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;

namespace LPS.APS.Application.Services;

/// <summary>
/// A35 投影器：把**真正判不明身份**的需求，映射为可落库的
/// <see cref="DemandScheduleTechnicalIssueRow"/>。
///
/// <para><b>只收一种</b>：<see cref="DemandStageChainBinding.Status"/> ＝
/// <see cref="StageChainBindingStatus.Conflict"/> 的绑定——
/// 即「请求实例未经证明、且候选链内容不一致 ⇒ 本需求不出链」的 Fail-Closed 结果。</para>
///
/// <para><b>为什么不收别的原因</b>（0号位 2026-11-24 裁决 v1.1 §3 / v1.2 §6 逐字）：
/// 「289 条 RoleConflict <b>不等于</b> 289 条同型号歧义。逐 Demand 按合法 Workset 选出链后应恢复正常需求；
/// <b>只有真实身份不可判明的具体边</b>记技术 Issue，不得影响其它订单。」
/// ⇒ <c>NO_CHAIN</c>（本请求无链）、<c>NO_ANCHOR</c>（三键全空）、<c>NO_CHAIN</c>（本批无该物料行）都<b>不是</b>技术异常：
/// 前两者是数据缺口、后者是采购件类的合法形态，收进来就是把「缺数据」误标成「出问题」。</para>
///
/// <para><b>逐真实边一行</b>（0号位 2026-11-27 G4 FRZ-05）：
/// 「A35 边级 Issue 按<b>真实 BindingKey</b> 登记，不能统一降为 NULL、冒充解析成功或以另一边覆盖；
/// <b>不同真实边不得合并覆盖</b>；BindingKey=NULL 仅用于真正需求级 Issue。」
///   ⇒ 旧实现「同需求同形状键的多条父边合并成一行、把各条 ChainRefId 塞进证据」**已判不合规**：
///   那是把不同真实边压在一行，读侧无法逐边核对。现按 <see cref="DemandStageChainBinding.BindingKey"/>
///   （已编入父件与边 Workset）**一条边一行**；仅当 (需求键, BindingKey, 技术码) **完全相同**
///   （同一绑定重复出现）才去重——那是同一行的重复输入，不是两条边。</para>
///
/// <para><b>证据里不复制数量</b>：裁决要求「不可承诺数量<b>引用</b>」而非复制第二份权威账
/// ⇒ 只写引用出处，不写数值。权威数量仍在 LPD／未排账里。</para>
/// </summary>
public static class DemandTechnicalIssueProjector
{
    /// <summary>投影结果。</summary>
    public sealed class Result
    {
        public IReadOnlyList<DemandScheduleTechnicalIssueRow> Rows { get; init; }
            = Array.Empty<DemandScheduleTechnicalIssueRow>();

        /// <summary>绑定状态为 CONFLICT 的**绑定条数**（＝本次应收的技术异常边数，含被去重的重复输入）。</summary>
        public int ConflictDemandCount { get; init; }

        /// <summary>CONFLICT 绑定在需求表里找不到对应需求 ⇒ 未产行（正常应为 0）。</summary>
        public int ConflictWithoutDemand { get; init; }

        /// <summary>
        /// 同一 (需求键, BindingKey, 技术码) 重复出现 ⇒ 只留一行并计数（唯一键约束所致，正常应为 0）。
        /// **这不是「边被合并」**：键相同即同一条边。
        /// </summary>
        public int DuplicateBindingRows { get; init; }

        /// <summary>一个需求下出现**多条不同真实边**（各自一行）的需求数（诊断用，正常应极少）。</summary>
        public int MultiEdgeDemandCount { get; init; }

        /// <summary>上述需求涉及的真实边总数。</summary>
        public int MultiEdgeTotal { get; init; }
    }

    /// <summary>
    /// 投影。
    /// </summary>
    /// <param name="planVersionId">计划版本 Id。</param>
    /// <param name="scheduleRunId"><c>PlanVersion.SourceScheduleRunId</c>。</param>
    /// <param name="domainKey">域键。</param>
    /// <param name="demands">本次需求（提供 OrderId／MaterialId／DemandKey 等身份列）。</param>
    /// <param name="bindings">逐需求绑定（<see cref="DemandStageChainBinding"/>）。</param>
    /// <param name="createdAt">创建时间（BulkCopy 未映射列取不到列默认值，须显式给）。</param>
    public static Result Project(
        int planVersionId,
        int scheduleRunId,
        string domainKey,
        IReadOnlyList<LogicalProductionDemand>? demands,
        IReadOnlyList<DemandStageChainBinding>? bindings,
        DateTime? createdAt = null)
    {
        var rows = new List<DemandScheduleTechnicalIssueRow>();
        if (bindings is null || bindings.Count == 0)
            return new Result { Rows = rows };

        var demandByKey = new Dictionary<string, LogicalProductionDemand>(StringComparer.Ordinal);
        foreach (var d in demands ?? Array.Empty<LogicalProductionDemand>())
            if (!string.IsNullOrEmpty(d.LogicalDemandKey))
                demandByKey.TryAdd(d.LogicalDemandKey, d);

        // 需求级角色冲突判据：同一需求被挂上**不同 StageScopeType** 的绑定（跨全部状态统计，
        //   因为「角色冲突」看的是绑定事实本身，不是它有没有出链）。
        var scopesByDemand = bindings
            .Where(b => !string.IsNullOrEmpty(b.LogicalDemandKey))
            .GroupBy(b => b.LogicalDemandKey, StringComparer.Ordinal)
            .ToDictionary(
                g => g.Key,
                g => g.Select(b => b.StageScopeType ?? string.Empty)
                       .Where(s => !string.IsNullOrEmpty(s))
                       .Distinct(StringComparer.Ordinal)
                       .Count(),
                StringComparer.Ordinal);

        var conflictCount = 0;
        var withoutDemand = 0;
        var duplicates = 0;
        var now = createdAt ?? DateTime.Now;

        // 唯一键约束 = (PV, LogicalDemandKey, BindingKey, IssueCode) —— 同键重复输入只留一行。
        var emitted = new HashSet<(string Demand, string? Binding, string Code)>();
        var rowsPerDemand = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var b in bindings)
        {
            if (!string.Equals(b.Status, StageChainBindingStatus.Conflict, StringComparison.Ordinal))
                continue;

            conflictCount++;

            if (string.IsNullOrEmpty(b.LogicalDemandKey)
                || !demandByKey.TryGetValue(b.LogicalDemandKey, out var demand))
            {
                withoutDemand++;
                continue;
            }

            var issueCode = ResolveIssueCode(b, scopesByDemand.TryGetValue(b.LogicalDemandKey, out var scopeCount) && scopeCount > 1);

            if (!emitted.Add((b.LogicalDemandKey, b.BindingKey, issueCode)))
            {
                duplicates++;
                continue;
            }

            rows.Add(new DemandScheduleTechnicalIssueRow
            {
                PlanVersionId      = planVersionId,
                ScheduleRunId      = scheduleRunId,
                DomainKey          = domainKey,
                LogicalDemandKey   = b.LogicalDemandKey,
                // G4：边级 Issue 按真实 BindingKey 登记；为 NULL 只允许「真正需求级 Issue」。
                //   本表当前只产边级（CONFLICT 由具体绑定触发）⇒ 恒带键；键里已编入父件与边 Workset。
                BindingKey         = string.IsNullOrEmpty(b.BindingKey) ? null : b.BindingKey,
                DemandKey          = string.IsNullOrWhiteSpace(demand.DemandKey) ? null : demand.DemandKey,
                OrderId            = demand.OrderId,
                MaterialId         = demand.MaterialId > 0 ? demand.MaterialId : (int?)null,
                StageScopeType     = b.StageScopeType,
                ResolvedBOMNO      = b.ResolvedBOMNO,
                RepWorksetId       = b.RepWorksetId,
                IssueCode          = issueCode,
                // Fail-Closed：本需求确实排不出来 ⇒ ERROR（WARN 会被当成"可忽略"）。
                Severity           = "ERROR",
                // 0号位 已裁：显式赋 DETECTED，不靠列默认值、不加 CHECK。
                IssueStatus        = DemandScheduleIssueStatus.Detected,
                EvidenceJson       = BuildEvidence(b, demand),
                CreatedAt          = now
            });

            rowsPerDemand[b.LogicalDemandKey] = rowsPerDemand.TryGetValue(b.LogicalDemandKey, out var c) ? c + 1 : 1;
        }

        var multiEdge = rowsPerDemand.Where(kv => kv.Value > 1).ToList();

        return new Result
        {
            Rows = rows,
            ConflictDemandCount = conflictCount,
            ConflictWithoutDemand = withoutDemand,
            DuplicateBindingRows = duplicates,
            MultiEdgeDemandCount = multiEdge.Count,
            MultiEdgeTotal = multiEdge.Sum(kv => kv.Value)
        };
    }

    /// <summary>
    /// 技术码判定（0号位 v1.20 §3 优先序：CAST/MACH 实体歧义 &gt; 角色冲突 &gt; 第三码）。
    /// </summary>
    private static string ResolveIssueCode(DemandStageChainBinding b, bool demandHasMultiScope)
    {
        if (HasCastMachAmbiguity(b.CandidateChainSignatures))
            return DemandScheduleIssueCode.MaterialIdentityAmbiguousCastMach;

        // 需求级角色冲突：同一需求被挂上不同 StageScopeType 的绑定。
        //   `ScopeOf(d)` 只取 `IsRootDemand` ⇒ 正常恒同 scope，本码当前恒 0，属防御性；
        //   一旦出现即准确记下，且**不把「同角色多父边」误标成角色冲突**（那仍是身份歧义）。
        if (demandHasMultiScope)
            return DemandScheduleIssueCode.StageChainRoleConflict;

        // 第三码为我方自造，已列待 0号位 裁定（登记簿 11-26 唯一请裁项）。
        return DemandScheduleIssueCode.StageChainIdentityAmbiguous;
    }

    /// <summary>
    /// 同型号实体歧义判据（0号位 11-24 v1.2 §6）：同一物料的候选链**分别以 CAST 阶段与 MACH 阶段为首**
    /// ⇒ 同一 ERP 物料号同时表达 CAST 半成品与 MACH 完成品。
    ///
    /// <para>只按**候选链首阶段**判定：单条链内「CAST→MACH」是正常工艺顺序，不构成本歧义；
    /// 必须两条**不同**候选链的链首分属 CAST 与 MACH 两族。</para>
    /// </summary>
    private static bool HasCastMachAmbiguity(IReadOnlyList<string>? signatures)
    {
        if (signatures is null || signatures.Count < 2) return false;

        static string FirstStage(string sig)
        {
            var first = sig.Split('|', 2)[0];
            var idx = first.IndexOf(':');
            return idx >= 0 ? first[(idx + 1)..] : first;
        }

        var firsts = signatures
            .Where(s => !string.IsNullOrEmpty(s))
            .Select(FirstStage)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var hasCast = firsts.Any(f => f.IndexOf("CAST", StringComparison.OrdinalIgnoreCase) >= 0);
        var hasMach = firsts.Any(f => f.IndexOf("MACH", StringComparison.OrdinalIgnoreCase) >= 0);
        return hasCast && hasMach;
    }

    /// <summary>
    /// 证据：候选链（构成歧义的那些路径）、真实边身份、原始请求键、拒绝原因。
    /// **不写数量**——裁决要求引用出处而非复制第二份权威账。
    /// </summary>
    private static string BuildEvidence(DemandStageChainBinding binding, LogicalProductionDemand demand)
    {
        var payload = new
        {
            Reason = "请求实例未经证明（非 ANCHORED 身份）且候选链内容不一致 ⇒ 不出链（J16-01 准入），"
                   + "该需求不产 Task、按未排真相计入 U",
            CandidateChainSignatures = binding.CandidateChainSignatures,
            CandidateChainCount      = binding.CandidateChainCount,
            // 真实边身份（G4：逐边可追溯，不以另一边覆盖）
            binding.BindingKey,
            ParentMaterialCode = binding.ParentMaterialCode,
            binding.StageScopeType,
            binding.ResolvedBOMNO,
            binding.RepWorksetId,
            // `ChainRefId` 仅在出链时才有；不出链为空 —— 保留它以区分「有链但未采用」与「根本没有链」。
            binding.ChainRefId,
            demand.RequestDetailId,
            demand.StartStageCode,
            demand.RequiredStageCode,
            // 数量只给**引用出处**，不给值：权威账在 LPD／未排账，本表不复制。
            UncommittedQtyRef = "LogicalProductionDemand.NetOutputQty（权威账不复制）"
        };
        return System.Text.Json.JsonSerializer.Serialize(payload);
    }
}
