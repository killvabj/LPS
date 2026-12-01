using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;

namespace LPS.APS.Application.Services;

/// <summary>
/// **需求保护的排序层口径**（0号位 2026-11-30 §1）：
/// 保护＝**Round1 内最前置优先组**，不是供需硬绑定、也不是新的排序枚举。
///
/// <para>实现方式＝对**已由原配置排好序**的 Round1 需求做**稳定分区**：
/// 受保护组整体前置，组内保持原排序；普通组顺序不变。
/// 这样既满足「普通排序不得反转保护组」，又不需要给 `DemandField` 加 `ProtectionStatus`。</para>
/// </summary>
public static class DemandProtectionOrdering
{
    /// <summary>
    /// 稳定分区：受保护需求在前、组内顺序不变；未保护需求在后、顺序不变。
    /// 若没有受保护项（或全部受保护）⇒ 原样返回（仅复制，不改顺序）。
    /// </summary>
    public static List<UpstreamDemand> ProtectedFirst(IReadOnlyList<UpstreamDemand> sorted)
    {
        if (sorted is null || sorted.Count == 0)
            return new List<UpstreamDemand>();

        static bool IsProtected(UpstreamDemand d) => string.Equals(
            d.ProtectionStatus, DemandProtectionTriggerEvaluator.ProtectedStatus, StringComparison.Ordinal);

        var protectedCount = sorted.Count(IsProtected);
        if (protectedCount == 0 || protectedCount == sorted.Count)
            return sorted.ToList();

        return sorted.Where(IsProtected)
            .Concat(sorted.Where(d => !IsProtected(d)))
            .ToList();
    }

    /// <summary>
    /// **单轮排序 + 保护前置**（生产与验收共用同一实现）。
    ///
    /// <para>先按原配置排序（`DemandPriorityExecutor`，含 EXPEDITE 本层前置），
    /// 再**仅对 Round1** 做稳定分区：受保护组整体前移、组内保持排序结果。</para>
    ///
    /// <para>抽成独立方法的动机：0号位 2026-11-29 §十 要求验收走**实际入口**；
    /// 验收夹具调用本方法即等同调用生产 `BuildDemandSequenceMapAsync` 的该段逻辑，
    /// 不再各自复刻一份排序/分区（复刻即第二个漂移源）。</para>
    /// </summary>
    internal static List<UpstreamDemand> SortRoundWithProtection(
        LPS.APS.Core.Interfaces.IDemandPriorityExecutor executor,
        IReadOnlyList<UpstreamDemand> demands,
        DemandPriorityConfig roundConfig,
        IReadOnlySet<long>? expediteOrderCanonicalIds,
        int round)
    {
        ArgumentNullException.ThrowIfNull(executor);
        ArgumentNullException.ThrowIfNull(demands);
        ArgumentNullException.ThrowIfNull(roundConfig);

        var sorted = executor.ExecutePrioritySort(demands, roundConfig, expediteOrderCanonicalIds);
        return round == DemandPriorityProjector.DefaultCompetitionRound
            ? ProtectedFirst(sorted)
            : sorted;
    }
}
