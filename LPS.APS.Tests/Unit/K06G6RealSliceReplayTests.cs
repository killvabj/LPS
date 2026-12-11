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
/// **G6：真实数据 + 当前构建的自洽重放**。
///
/// <para>问题背景：旧快照（`p5snap_*`）由旧构建产出，`context.json` 无四本账、无构建版本，
/// 与当前构建**不同源** ⇒ 重放无效（见 `K06G6RealDomainReplayTests` 的实测）。</para>
///
/// <para>本用例绕开该问题：用**当前构建**跑真实数据（`APS_G7_REAL_SLICE` 指向真实投影裁剪的
/// `DomainSolveRequest`），在 **P5 入口先落快照**，再从三件快照读回、单独跑 P5，与连续运行逐项比对。
/// 快照与重放同构建 ⇒ 版本一致性由构造保证。</para>
///
/// <para>入口：`APS_G7_REAL_SLICE`；未设则跳过。</para>
/// </summary>
public sealed class K06G6RealSliceReplayTests
{
    private const string EnvSlice = "APS_G7_REAL_SLICE";

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    private readonly ITestOutputHelper _output;

    public K06G6RealSliceReplayTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void 真实数据_当前构建落快照_读回单独跑P5_与连续运行一致()
    {
        var slicePath = Environment.GetEnvironmentVariable(EnvSlice);
        if (string.IsNullOrWhiteSpace(slicePath))
        {
            _output.WriteLine($"未设置 {EnvSlice}，跳过。");
            return;
        }

        Assert.True(File.Exists(slicePath), $"{EnvSlice} 指向的文件不存在");
        var request = JsonSerializer.Deserialize<DomainSolveRequest>(
            File.ReadAllBytes(slicePath!), Options);
        Assert.NotNull(request);

        var constraints = new PhaseOneConstraintBuilder().BuildConstraints(request!);
        var initial = new PhaseTwoInitialScheduler().Schedule(request!, constraints, CancellationToken.None);
        var diagnostics = new PhaseThreeDiagnostics().Diagnose(request!, initial, constraints);
        var repair = new PhaseFourLocalRepair().Repair(request!, initial, diagnostics, constraints, CancellationToken.None);

        var p5Entry = initial.ScheduledTasks.Concat(repair.RepairedTasks).ToList();
        Assert.NotEmpty(p5Entry);

        var dir = Path.Combine(Path.GetTempPath(), "aps_g6_slice_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // **同一个构建**：先落快照（P5 入口），再跑连续。
            PhaseFiveCompression.SnapshotPhase5InputsForTest(dir, p5Entry, request!, constraints, initial, repair);

            var swP5 = System.Diagnostics.Stopwatch.StartNew();
            var continuous = new PhaseFiveCompression()
                .Compress(request!, initial, repair, diagnostics, constraints);
            swP5.Stop();
            _output.WriteLine($"[G6-SLICE] P5 {swP5.Elapsed.TotalSeconds:F1}s Success={continuous.Success}");
            foreach (var kv in PhaseFiveCompression.SnapshotCrossRepairBreakdown().OrderByDescending(x => x.Value))
            {
                _output.WriteLine($"[G6-SUB] {kv.Key}: {kv.Value:F0} ms");
            }
            Assert.True(continuous.Success, continuous.ErrorMessage);

            // 读回三件，重建 + 灌回上下文，单独跑 P5。
            var requestB = JsonSerializer.Deserialize<DomainSolveRequest>(
                File.ReadAllBytes(Path.Combine(dir, "request.json")), Options)!;
            var tasksB = JsonSerializer.Deserialize<List<FinalTaskDraft>>(
                File.ReadAllBytes(Path.Combine(dir, "tasks.json")), Options)!;
            var constraintsB = new PhaseOneConstraintBuilder().BuildConstraints(requestB);
            PhaseFiveCompression.ApplyContextSnapshotForTest(
                constraintsB, PhaseFiveCompression.LoadContextSnapshot(dir));

            var scheduleB = new InitialScheduleResult();
            scheduleB.ScheduledTasks.AddRange(tasksB);
            PhaseFiveCompression.ApplyResultSnapshotForTest(
                scheduleB, PhaseFiveCompression.LoadContextSnapshot(dir));

            var replay = new PhaseFiveCompression()
                .Compress(requestB, scheduleB, new RepairResult(), new DiagnosticsResult(), constraintsB);

            _output.WriteLine($"[G6-SLICE] 连续 Tasks={continuous.FinalTasks.Count} "
                              + $"U={continuous.UnscheduledTasks.Sum(u => u.UnscheduledQty):G29}");
            _output.WriteLine($"[G6-SLICE] 重放 Tasks={replay.FinalTasks.Count} "
                              + $"U={replay.UnscheduledTasks.Sum(u => u.UnscheduledQty):G29}");

            Assert.True(replay.Success, replay.ErrorMessage);
            Assert.Equal(Signature(continuous), Signature(replay));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static string Signature(DomainSolveResult r)
        => string.Join("|", r.FinalTasks
            .Select(t => $"{t.SourceDraftId}|{t.StageCode}|{t.OperationCode}|{t.Quantity:G29}|"
                         + $"{t.PlannedStartTime:O}|{t.PlannedEndTime:O}|{t.ResourceId}")
            .OrderBy(x => x, StringComparer.Ordinal))
           + $"\nSHARE={r.AllocationShares.Sum(s => s.ComponentQty):G29}"
           + $"\nU={r.UnscheduledTasks.Sum(u => u.UnscheduledQty):G29}";
}
