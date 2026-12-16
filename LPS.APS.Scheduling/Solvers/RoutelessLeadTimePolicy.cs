using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;

namespace LPS.APS.Scheduling.Solvers;

/// <summary>
/// **R09-③｜「中间无 Routing Stage」提前期的唯一消费点**（2026-10-29 落码）。
///
/// <para><b>为什么单独立一个类</b>：这条提前期不是「Phase2 一家的事」——
/// 只要有一个阶段会**移动已排 Task**，它就必须遵守同一条下界，否则约束会被后面的阶段抹掉。
/// 实测过：只改 Phase2 时，Phase2 把 STAGE3 排到 05:00，**Phase5 `CompactGaps` 又把它前拉回 01:00**
/// （压实只看 Routing 边的 `LagTime`，不看无 Routing Stage 的提前期）。
/// ⇒ 三个消费点（Phase2 正/倒排、Phase4 传播、Phase5 压实）**必须调同一份代码**，
/// 各写一份迟早会分叉。</para>
///
/// <para><b>数据从哪来</b>：<see cref="ConstraintContext.RoutelessLeadStepsByDemand"/> 由
/// `PhaseOneConstraintBuilder.BuildRoutelessLeadSteps` 在 Phase1 一次算好；
/// 本类只做「按需查表 + 按 WORK 窗口推进/回退」，**不建表、不改表**。</para>
///
/// <para><b>不臆造时间</b>：缺 LT（`LeadTimeResolved = false`）或 WORK 窗口证明不了时
/// **不推进**（原值返回），由 `StageTimingNodeBuilder.BuildCore` 按同一函数、同一输入
/// 独立标 `CompletionTimeCertain = false`。本类**不造原因码、不写 TraceNotes**。</para>
/// </summary>
internal static class RoutelessLeadTimePolicy
{
    /// <summary>
    /// 正向：从 <paramref name="cursor"/> 起，把「<paramref name="fromStageCode"/> → <paramref name="toStageCode"/>」
    /// 之间那段无 Routing Stage 的提前期按有效生产小时往后推。无登记 / 同 Stage ⇒ 原值返回。
    /// </summary>
    public static DateTime Advance(
        DomainSolveRequest? request,
        ConstraintContext constraints,
        LogicalProductionDemand demand,
        string? fromStageCode,
        string? toStageCode,
        DateTime cursor)
    {
        TryAdvance(request, constraints, demand, fromStageCode, toStageCode, cursor,
            out var end, out _);
        return end;
    }

    /// <summary>
    /// 与 <see cref="Advance"/> **同一实现**，并额外回答「这一段能否被证明」。
    ///
    /// <para><b>为什么要这个出参</b>（0号位 v2.28 §一）：`Advance` 对
    /// 「没有登记 / LT 未解析 / LT=0 / WORK 窗口不足」**一律返回原值**，调用方分不开。
    /// 而 0号位 明确：**缺真实 LT 属 `STAGE_LEADTIME_MISSING`，不得作可消费时间**；
    /// 而 `LT = 0` 是**合法命中值**（时间确定、不需要 WORK 窗口）。两者必须区分。</para>
    ///
    /// <para><b>resolved 的口径</b>：区间内**没有任何 leg** ⇒ <c>false</c>（无从证明，保守）；
    /// 每个 leg 都 <c>LeadTimeResolved</c> 且（<c>Hours = 0</c> 或 WORK 推进成功）⇒ <c>true</c>；
    /// 任一 leg 未解析或推进失败 ⇒ <c>false</c>。</para>
    ///
    /// <para>返回值表示「是否真的向后推进过」（供既有调用方语义保持一致）；
    /// <paramref name="end"/> 无论成败都给出最终游标（等价于 <see cref="Advance"/> 的结果）。</para>
    /// </summary>
    public static bool TryAdvance(
        DomainSolveRequest? request,
        ConstraintContext constraints,
        LogicalProductionDemand demand,
        string? fromStageCode,
        string? toStageCode,
        DateTime cursor,
        out DateTime end,
        out bool resolved)
        => TryAdvance(request, constraints, demand, fromStageCode, toStageCode, cursor,
            out end, out resolved, out _);

    /// <summary>
    /// 与 <see cref="TryAdvance(DomainSolveRequest?, ConstraintContext, LogicalProductionDemand, string?, string?, DateTime, out DateTime, out bool)"/>
    /// 同一实现，并额外回答 **「这一段是否登记过任何 leg」**（0号位 v2.29 §2.2
    /// 「仅查链尾参数可能掩盖中间缺段」）。
    ///
    /// <para>为什么要这个出参：<c>resolved == false</c> 有两种完全不同的原因 ——
    /// ① **整段没有任何 leg 登记**（链尾段本来就不登记，可由链尾参数兜底）；
    /// ② **有 leg、但某一片未解析或 WORK 推进失败**（= 中间缺段，**不得跳过它**去只算链尾，
    ///    否则会算早）。调用方必须能区分，不能把它们混成一个 false。</para>
    /// </summary>
    public static bool TryAdvance(
        DomainSolveRequest? request,
        ConstraintContext constraints,
        LogicalProductionDemand demand,
        string? fromStageCode,
        string? toStageCode,
        DateTime cursor,
        out DateTime end,
        out bool resolved,
        out bool anyLegRegistered)
    {
        end = cursor;
        resolved = false;
        anyLegRegistered = false;

        var legs = FindLegs(constraints, demand, fromStageCode, toStageCode);
        anyLegRegistered = legs is { Count: > 0 };
        if (legs is null || legs.Count == 0 || request is null)
        {
            return false;
        }

        var advanced = false;
        resolved = true;
        foreach (var leg in legs)
        {
            if (!leg.LeadTimeResolved)
            {
                resolved = false;
                continue;
            }

            // LT = 0 是**合法命中值**：时间确定，不需要任何 WORK 窗口。
            if (leg.Hours <= 0m)
            {
                continue;
            }

            if (StageTimingNodeBuilder.TryAdvanceByWorkHours(
                    request, demand, leg.StageCode, end, leg.Hours, out var legEnd, out _,
                    stageFactoryIdByDemandStage: constraints.StageFactoryIdByDemandStage))
            {
                end = legEnd;
                advanced = true;
            }
            else
            {
                // WORK 窗口证明不了 ⇒ 这一段不可证明（游标仍按已解析部分前进，与 Advance 逐字一致）。
                resolved = false;
            }
        }

        return advanced;
    }

    /// <summary>
    /// 反向：与 <see cref="Advance"/> 严格镜像 —— 让前一个 Routing Stage **更早结束**同样多的有效工时。
    /// 倒排/后继上界用它，保证同一份输入换个方向排出来的时间链一致。
    /// </summary>
    public static DateTime Retreat(
        DomainSolveRequest? request,
        ConstraintContext constraints,
        LogicalProductionDemand demand,
        string? fromStageCode,
        string? toStageCode,
        DateTime cursor)
    {
        var legs = FindLegs(constraints, demand, fromStageCode, toStageCode);
        if (legs is null || legs.Count == 0 || request is null)
        {
            return cursor;
        }

        // 倒排时 leg 的消耗顺序是**倒序**（链上最后一个无 Routing Stage 最先回退）。
        for (var i = legs.Count - 1; i >= 0; i--)
        {
            var leg = legs[i];
            if (!leg.LeadTimeResolved || leg.Hours <= 0m)
            {
                continue;
            }

            if (StageTimingNodeBuilder.TryRetreatByWorkHours(
                    request, demand, leg.StageCode, cursor, leg.Hours, out var start, out _,
                    stageFactoryIdByDemandStage: constraints.StageFactoryIdByDemandStage))
            {
                cursor = start;
            }
        }

        return cursor;
    }

    /// <summary>
    /// **2026-12-16 D1-a 第二步：链首无 OP 段（`FromStageCode = 空`）的硬下界，唯一实现。**
    ///
    /// <para><b>为什么收进本类</b>：本类立类原则逐字「只要有一个阶段会**移动已排 Task**，
    /// 它就必须遵守同一条下界」。链首段 LT 在 Phase2 起排时是硬下界；Phase5 `CompactGaps` /
    /// `OptimizeSegment` 会前移 Task，若读不到同一条下界就会把它**压回 `PlanningStart`**
    /// （反例 `A1第二步_Phase5压实不得抹掉链首下界_FORWARD有限产能` 实测开工被拉回 00:00）。
    /// 故 Phase2 起排判定与 Phase4/5 压实**共用本方法**，不各写一份。</para>
    ///
    /// <para><b>与中间段的差别</b>：中间段走 <see cref="FindLegs"/>（要求 from/to 均非空）；
    /// 链首段 `FromStageCode = 空`，`FindLegs` 取不到 ⇒ 本方法**直读登记表**按 `ToStageCode` 命中。
    /// 推时仍用与 Phase2/Phase5 同一个 `TryAdvanceByWorkHoursWithFactory`。</para>
    ///
    /// <para><b>不臆造</b>：任一 leg 未解析（`LeadTimeResolved=false`）或 WORK 推不动 ⇒
    /// 返回 <c>false</c>、<paramref name="end"/> 原值（调用方不得据此抬下界/起排）。
    /// `LT = 0` 是合法命中值，由推时函数原样处理。</para>
    /// </summary>
    public static bool TryAdvanceLegs(
        DomainSolveRequest request,
        ConstraintContext constraints,
        LogicalProductionDemand demand,
        IReadOnlyList<ConstraintContext.RoutelessLeadLeg> legs,
        DateTime cursor,
        out DateTime end)
    {
        end = cursor;
        if (legs is not { Count: > 0 })
        {
            return false;
        }

        // `IsLeadTimeOnly`（FINAL/OUTS 无部门 ⇒ 走厂级 WORK 行）只在推时用到，故按需建表。
        Dictionary<string, StageLeadTimeFact>? ltFacts = null;

        foreach (var leg in legs)
        {
            if (!leg.LeadTimeResolved)
            {
                return false;
            }

            ltFacts ??= request.StageLeadTimes
                .Where(f => f.MaterialId == demand.MaterialId)
                .GroupBy(f => f.StageCode, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

            var isLeadTimeOnly = ltFacts.TryGetValue(leg.StageCode, out var lt) && lt.IsLeadTimeOnly;

            if (!StageTimingNodeBuilder.TryAdvanceByWorkHoursWithFactory(
                    request, demand, leg.StageCode, end, leg.Hours, out var legEnd, out _,
                    out _, isLeadTimeOnly,
                    stageFactoryIdByDemandStage: constraints.StageFactoryIdByDemandStage))
            {
                return false;
            }

            end = legEnd;
        }

        return true;
    }

    /// <summary>
    /// 把 <paramref name="cursor"/> 抬到「该需求链首无 OP 段（From=空）→ <paramref name="toStageCode"/>」
    /// 的提前期完成时刻。无链首段 / `ToStageCode` 不命中 / 不可证 ⇒ **原值返回**
    /// （与 <see cref="Advance"/> 同语义：无登记即不改）。
    ///
    /// <para><b>调用口径</b>：链首段之前没有任何真实 Task，其时间原点是 `request.PlanningStart`
    /// ⇒ 调用方应传 `request.PlanningStart` 作 <paramref name="cursor"/>，再与既有 floor 取 max
    /// （**不要**传已抬高的 floor，否则会在物料下界之上再叠一段 LT＝双计）。</para>
    /// </summary>
    public static DateTime AdvanceHead(
        DomainSolveRequest? request,
        ConstraintContext constraints,
        LogicalProductionDemand demand,
        string? toStageCode,
        DateTime cursor)
    {
        if (request is null || string.IsNullOrEmpty(toStageCode))
        {
            return cursor;
        }

        if (!constraints.RoutelessLeadStepsByDemand.TryGetValue(demand.LogicalDemandKey, out var steps)
            || steps is null)
        {
            return cursor;
        }

        foreach (var step in steps)
        {
            if (step.FromStageCode.Length != 0)
            {
                continue;
            }

            if (!string.Equals(step.ToStageCode, toStageCode, StringComparison.Ordinal))
            {
                continue;
            }

            return TryAdvanceLegs(request, constraints, demand, step.Legs, cursor, out var end)
                ? end
                : cursor;   // 不可证 ⇒ 不抬（保守，不臆造时间）
        }

        return cursor;
    }

    /// <summary>
    /// 取 `(fromStage → toStage)` 这一段「中间无 Routing Stage」的 leg 列表。
    /// 无登记 / 同 Stage / 任一端为空 ⇒ <c>null</c>（调用方原值返回，等于改造前行为）。
    /// </summary>
    private static IReadOnlyList<ConstraintContext.RoutelessLeadLeg>? FindLegs(
        ConstraintContext constraints,
        LogicalProductionDemand demand,
        string? fromStageCode,
        string? toStageCode)
    {
        if (string.IsNullOrEmpty(fromStageCode) || string.IsNullOrEmpty(toStageCode))
        {
            return null;
        }

        // 同一 Stage 内换工序 ⇒ 不存在「中间 Stage」。
        if (string.Equals(fromStageCode, toStageCode, StringComparison.Ordinal))
        {
            return null;
        }

        var byDemand = constraints.RoutelessLeadStepsByDemand;
        if (byDemand.Count == 0)
        {
            return null;
        }

        if (!byDemand.TryGetValue(demand.LogicalDemandKey, out var steps) || steps is null)
        {
            return null;
        }

        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            if (string.Equals(step.FromStageCode, fromStageCode, StringComparison.Ordinal) &&
                string.Equals(step.ToStageCode, toStageCode, StringComparison.Ordinal))
            {
                return step.Legs;
            }
        }

        return null;
    }
}
