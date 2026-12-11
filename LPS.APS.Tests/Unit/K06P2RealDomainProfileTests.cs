using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;
using Xunit.Abstractions;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **G5 真实域 P2 热点测量**（2026-12-11）。
///
/// <para>P1/P5 已有实测；P2 是生产侧最大头，但从未在真实域上量过。
/// 本用例只做测量：读真实 `request.json` → `BuildConstraints` → `PhaseTwoInitialScheduler.Schedule`
/// → 打印分段与热点表。<b>不做任何判定</b>（未排是业务结果，不算测试失败）。</para>
///
/// <para>入口：`APS_P2_REAL_DIR` 指向含 `request.json` 的目录；未设则跳过。
/// 进度：`APS_PROGRESS_FILE`（P2 每 2000 需求一行）；慢需求：`APS_PHASE2_SLOW_MS`。</para>
/// </summary>
public sealed class K06P2RealDomainProfileTests
{
    private const string EnvDir = "APS_P2_REAL_DIR";

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    private readonly ITestOutputHelper _output;

    public K06P2RealDomainProfileTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void 真实域_P2_分段与热点测量()
    {
        var dir = Environment.GetEnvironmentVariable(EnvDir);
        if (string.IsNullOrWhiteSpace(dir))
        {
            _output.WriteLine($"未设置 {EnvDir}，跳过。");
            return;
        }

        var path = Path.Combine(dir!, "request.json");
        Assert.True(File.Exists(path), $"{EnvDir} 缺少 request.json");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var request = JsonSerializer.Deserialize<DomainSolveRequest>(File.ReadAllBytes(path), Options)!;
        _output.WriteLine($"[P2-REAL] request 载入 {sw.Elapsed.TotalSeconds:F1}s 需求={request.LogicalProductionDemands.Count}");

        // 2026-12-11（0号位 v1.5 A2-②「小域/代表放大三档」）：按 LPD 截断做规模档，
        //   主数据（工序/资格/日历/资源）保持全量 ⇒ 只缩小需求规模，不改任何判据。
        var maxRaw = Environment.GetEnvironmentVariable("APS_P2_MAX_DEMANDS");
        if (int.TryParse(maxRaw, out var maxDemands) && maxDemands > 0
            && request.LogicalProductionDemands.Count > maxDemands)
        {
            // 属性为 init-only / IReadOnlyList ⇒ 经自动属性后备字段替换（仅本测量夹具使用）。
            var prop = typeof(DomainSolveRequest).GetProperty(nameof(DomainSolveRequest.LogicalProductionDemands))!;
            var backing = prop.DeclaringType!.GetField($"<{prop.Name}>k__BackingField",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            backing.SetValue(request, request.LogicalProductionDemands.Take(maxDemands).ToList());
            _output.WriteLine($"[P2-REAL] 截断 LPD 至 {request.LogicalProductionDemands.Count}（APS_P2_MAX_DEMANDS={maxDemands}）");
        }

        sw.Restart();
        var constraints = new PhaseOneConstraintBuilder().BuildConstraints(request);
        _output.WriteLine($"[P2-REAL] P1 BuildConstraints {sw.Elapsed.TotalSeconds:F1}s");

        foreach (var kv in PhaseOneConstraintBuilder.SnapshotBreakdown().OrderByDescending(x => x.Value).Take(8))
        {
            _output.WriteLine($"[P2-P1] {kv.Key}: {kv.Value:F0} ms");
        }

        // 2026-12-11：解释「LPD 151,720 vs P2 排序 151,712」的 8 条差——
        //   跨物料依赖环成员按既有规则不进排序、记未排（`CrossMaterialCycleKeys`），不是静默丢弃。
        _output.WriteLine($"[P2-P1] LPD={request.LogicalProductionDemands.Count} "
                          + $"Order={constraints.CrossMaterialOrder.Count} "
                          + $"CycleKeys={constraints.CrossMaterialCycleKeys.Count} "
                          + $"HasCycle={constraints.CrossMaterialHasCycle}");

        if (Environment.GetEnvironmentVariable("APS_P2_P1_ONLY") == "1")
        {
            return;
        }

        sw.Restart();
        using var scope = SolverDiagnostics.BeginScope();
        var result = new PhaseTwoInitialScheduler()
            .Schedule(request, constraints, CancellationToken.None);
        var p2Seconds = sw.Elapsed.TotalSeconds;

        _output.WriteLine($"[P2-REAL] P2 {p2Seconds:F1}s Tasks={result.ScheduledTasks.Count} "
                          + $"ΣQty={result.ScheduledTasks.Sum(t => t.Quantity):G29} "
                          + $"Unscheduled={result.UnscheduledDemandKeys.Count}");

        var hotspots = new List<(int Index, double Ms, long Calls)>();
        for (var i = 0; i < SolverDiagnostics.Counters.HotspotCount; i++)
        {
            var ms = scope.Counters.HotspotMs(i);
            if (ms > 0.5) hotspots.Add((i, ms, scope.Counters.HotspotCallCount(i)));
        }

        foreach (var h in hotspots.OrderByDescending(x => x.Ms).Take(20))
        {
            _output.WriteLine($"[P2-HOT] #{h.Index}: {h.Ms:F0} ms calls={h.Calls}");
        }
    }
}
