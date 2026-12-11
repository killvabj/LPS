using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace LPS.APS.Scheduling.Solvers;

/// <summary>
/// **Phase2 单需求剖析**（2026-12-10）：定位「Phase2 为什么慢」到**具体需求 + 具体热点**。
///
/// <para>用法：在 Phase2 主循环体首行 <c>using var _p = Phase2DemandProfiler.Enter(demand);</c>。
/// <c>continue</c>/<c>break</c>/异常都会在离开作用域时结算，不漏计。</para>
///
/// <para>记录：需求键、物料、净量、耗时，以及若干热点在该需求内的增量（找槽、候选试排、
/// 克隆、占用排序检查等）。超过阈值才落盘，避免逐条写盘。</para>
///
/// <para>配置：`APS_PHASE2_SLOW_MS` 阈值（默认 2000ms）；`APS_PHASE2_PROFILE_DIR` 目录
/// （默认 `%TEMP%/aps_p2_slow`；设 `off` 关闭）。**只在慢需求上写盘**，成功快路径几乎零开销。</para>
/// </summary>
internal static class Phase2DemandProfiler
{
    private static readonly int[] Watched =
    {
        SolverDiagnostics.Hotspot.SlotSearch,
        SolverDiagnostics.Hotspot.BatchPlanTrial,
        SolverDiagnostics.Hotspot.DemandSchedule,
        SolverDiagnostics.Hotspot.TimelineClone,
        SolverDiagnostics.Hotspot.CloneOccupancy,
        SolverDiagnostics.Hotspot.CloneTaskList,
        SolverDiagnostics.Hotspot.CloneShares,
        SolverDiagnostics.Hotspot.EligibleResolve,
        SolverDiagnostics.Hotspot.OccSortedCheck
    };

    internal static readonly object Gate = new();
    internal static readonly List<Phase2SlowRecord> SlowForTest = new();

    internal static Phase2DemandScope Enter(
        LPS.APS.Core.Dto.LogicalProductionDemand demand, ConstraintContext constraints)
        => new(demand, constraints);

    internal sealed record Phase2SlowRecord(
        string DemandKey, int MaterialId, decimal NetQty, double Ms,
        IReadOnlyDictionary<int, double> HotspotMs,
        int RoutingOps, int EligibilityRows, int PathCount, int CalendarResourceCount);

    internal readonly struct Phase2DemandScope : IDisposable
    {
        private readonly LPS.APS.Core.Dto.LogicalProductionDemand _demand;
        private readonly ConstraintContext _constraints;
        private readonly long _start;
        private readonly double[] _hotspotStart;

        internal Phase2DemandScope(
            LPS.APS.Core.Dto.LogicalProductionDemand demand, ConstraintContext constraints)
        {
            _demand = demand;
            _constraints = constraints;
            var counters = SolverDiagnostics.LiveCounters;
            _start = System.Diagnostics.Stopwatch.GetTimestamp();
            _hotspotStart = new double[Watched.Length];
            if (counters is not null)
            {
                for (var i = 0; i < Watched.Length; i++)
                {
                    _hotspotStart[i] = counters.HotspotMs(Watched[i]);
                }
            }
        }

        public void Dispose()
        {
            var elapsedMs = (System.Diagnostics.Stopwatch.GetTimestamp() - _start)
                            * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

            var threshold = 2000.0;
            var thresholdRaw = Environment.GetEnvironmentVariable("APS_PHASE2_SLOW_MS");
            if (int.TryParse(thresholdRaw, out var t) && t > 0) threshold = t;

            if (elapsedMs < threshold) return;

            var deltas = new Dictionary<int, double>();
            var counters = SolverDiagnostics.LiveCounters;
            if (counters is not null && _hotspotStart.Length == Watched.Length)
            {
                for (var i = 0; i < Watched.Length; i++)
                {
                    var d = counters.HotspotMs(Watched[i]) - _hotspotStart[i];
                    if (d > 0.5) deltas[Watched[i]] = d;
                }
            }

            var materialId = _demand.MaterialId;
            var ops = 0;
            var paths = 0;
            if (_constraints.RoutingGraphs.TryGetValue(materialId, out var byPath) && byPath is not null)
            {
                paths = byPath.Count;
                var total = 0;
                foreach (var g in byPath.Values) total += g.Operations.Count;
                ops = paths > 0 ? total / paths : 0;
            }

            var elig = 0;
            foreach (var kv in _constraints.OperationResourceEligibility)
            {
                if (kv.Key.MaterialId == materialId) elig += kv.Value.Count;
            }

            var calRes = _constraints.ResourceCalendars.Count;

            var record = new Phase2SlowRecord(
                _demand.LogicalDemandKey, _demand.MaterialId, _demand.NetOutputQty, elapsedMs, deltas,
                ops, elig, paths, calRes);

            lock (Gate)
            {
                SlowForTest.Add(record);
                if (SlowForTest.Count > 200) SlowForTest.RemoveAt(0);
            }

            var configured = Environment.GetEnvironmentVariable("APS_PHASE2_PROFILE_DIR");
            if (string.Equals(configured, "off", StringComparison.OrdinalIgnoreCase)) return;

            try
            {
                var dir = string.IsNullOrWhiteSpace(configured)
                    ? Path.Combine(Path.GetTempPath(), "aps_p2_slow")
                    : configured!;
                Directory.CreateDirectory(dir);
                var path = Path.Combine(dir, "p2_slow_" + DateTime.Now.ToString("yyyyMMdd") + ".jsonl");
                File.AppendAllText(path, JsonSerializer.Serialize(record) + Environment.NewLine);
            }
            catch
            {
                // 剖析绝不影响求解。
            }
        }
    }
}
