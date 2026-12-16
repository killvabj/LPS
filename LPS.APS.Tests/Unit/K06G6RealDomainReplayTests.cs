using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;
using Xunit.Abstractions;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **G6 真实域 Phase5 单跑**：用真实运行落下的三件快照（request/tasks/context）离线只跑 P5。
///
/// <para>入口：`APS_P5_REPLAY_DIR` 指向快照目录（含 request.json / tasks.json / context.json）。
/// 未设则跳过；设了但文件缺失 ⇒ 失败。</para>
///
/// <para>验证点：真实域下 P5 能靠 `context.json` 正常完成，不出现「不带上下文重放的假硬错」。</para>
/// </summary>
public sealed class K06G6RealDomainReplayTests
{
    private const string EnvDir = "APS_P5_REPLAY_DIR";

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    private readonly ITestOutputHelper _output;

    public K06G6RealDomainReplayTests(ITestOutputHelper output) => _output = output;

    private static void Mark(string msg)
    {
        try
        {
            File.AppendAllText(@"D:/tmp/g6replay_progress.log",
                DateTime.Now.ToString("HH:mm:ss") + " " + msg + Environment.NewLine);
        }
        catch { }
    }

    [Fact]
    public void 真实快照_只重建上下文灌回_单独跑P5_必须成功()
    {
        var dir = Environment.GetEnvironmentVariable(EnvDir);
        if (string.IsNullOrWhiteSpace(dir))
        {
            _output.WriteLine($"未设置 {EnvDir}，跳过。");
            return;
        }

        foreach (var name in new[] { "request.json", "tasks.json", "context.json" })
        {
            Assert.True(File.Exists(Path.Combine(dir!, name)), $"{EnvDir} 缺少 {name}");
        }

        Mark("开始 request 反序列化");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var request = JsonSerializer.Deserialize<DomainSolveRequest>(
            File.ReadAllBytes(Path.Combine(dir!, "request.json")), Options);
        Assert.NotNull(request);
        Mark("request 载入完成"); _output.WriteLine($"[G6-REAL] request 载入 {sw.Elapsed.TotalSeconds:F1}s 需求={request!.LogicalProductionDemands.Count}");

        Mark("开始 tasks 反序列化");
        sw.Restart();
        var tasks = JsonSerializer.Deserialize<List<FinalTaskDraft>>(
            File.ReadAllBytes(Path.Combine(dir!, "tasks.json")), Options);
        Assert.NotNull(tasks);
        Mark("tasks 载入完成"); _output.WriteLine($"[G6-REAL] tasks 载入 {sw.Elapsed.TotalSeconds:F1}s Task={tasks!.Count}");

        Mark("开始 BuildConstraints");
        sw.Restart();
        var constraints = new PhaseOneConstraintBuilder().BuildConstraints(request);
        var snapshot = PhaseFiveCompression.LoadContextSnapshot(dir!);
        PhaseFiveCompression.ApplyContextSnapshotForTest(constraints, snapshot);
        Mark("上下文重建完成"); _output.WriteLine($"[G6-REAL] 重建上下文 {sw.Elapsed.TotalSeconds:F1}s "
                          + $"批选路={snapshot.ChosenBatchRoutePaths.Count}");

        var schedule = new InitialScheduleResult();
        schedule.ScheduledTasks.AddRange(tasks);
        // Same restore path as K06G6Phase5ReplayFromContextTests.
        PhaseFiveCompression.ApplyResultSnapshotForTest(schedule, snapshot);

        Mark("开始 P5");
        sw.Restart();
        using var scope = SolverDiagnostics.BeginScope();
        var result = new PhaseFiveCompression()
            .Compress(request, schedule, new RepairResult(), new DiagnosticsResult(), constraints);

        // 跨物料校正内部子段（定位剩余热点）
        foreach (var kv in PhaseFiveCompression.SnapshotCrossRepairBreakdown().OrderByDescending(x => x.Value))
        {
            _output.WriteLine($"[G6-SUB] {kv.Key}: {kv.Value:F0} ms");
            Mark($"SUB {kv.Key} {kv.Value:F0}ms");
        }

        // 热点分解（0..HotspotCount-1，按毫秒降序）：跑 1 小时不能是黑盒。
        var hotspots = new List<(int Index, double Ms, long Calls)>();
        for (var i = 0; i < SolverDiagnostics.Counters.HotspotCount; i++)
        {
            var ms = scope.Counters.HotspotMs(i);
            if (ms > 0.5) hotspots.Add((i, ms, scope.Counters.HotspotCallCount(i)));
        }
        foreach (var h in hotspots.OrderByDescending(x => x.Ms).Take(15))
        {
            _output.WriteLine($"[G6-HOT] #{h.Index}: {h.Ms:F0} ms  calls={h.Calls}");
            Mark($"HOT #{h.Index} {h.Ms:F0}ms calls={h.Calls}");
        }
        Mark("P5 完成"); _output.WriteLine($"[G6-REAL] P5 {sw.Elapsed.TotalSeconds:F1}s  Success={result.Success}");
        _output.WriteLine($"[G6-REAL] FinalTasks={result.FinalTasks.Count} "
                          + $"ΣQty={result.FinalTasks.Sum(t => t.Quantity):G29} "
                          + $"Unscheduled={result.UnscheduledTasks.Count} "
                          + $"ΣU={result.UnscheduledTasks.Sum(u => u.UnscheduledQty):G29}");

        Assert.True(result.Success, result.ErrorMessage);
    }
}
