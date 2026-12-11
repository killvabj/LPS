using System;
using System.IO;

namespace LPS.APS.Scheduling.Solvers;

/// <summary>
/// **求解进度上报**（2026-12-10）：让别人能**看着进度等**，而不是干等。
///
/// <para>用法：<c>SolveProgressReporter.Report("Phase5", "Shares", 4, 10)</c>。</para>
///
/// <para>配置：`APS_PROGRESS_FILE` 指向日志路径（追加写，每行一条）；未设则**完全空操作**，
/// 生产零 I/O。写失败一律吞掉，绝不影响求解。</para>
///
/// <para>Phase2 粒度为每 N 条需求一次（N 取 `APS_PROGRESS_EVERY`，默认 2000）；
/// Phase5 粒度为固定阶段边界。</para>
/// </summary>
internal static class SolveProgressReporter
{
    private const string FileVariable = "APS_PROGRESS_FILE";
    private static long _t0;

    /// <summary>重置计时基准（每个 Phase 入口调用一次）。</summary>
    internal static void ResetTimer() => _t0 = System.Diagnostics.Stopwatch.GetTimestamp();

    private static double ElapsedSec()
        => _t0 == 0 ? 0
           : (System.Diagnostics.Stopwatch.GetTimestamp() - _t0) * 1.0 / System.Diagnostics.Stopwatch.Frequency;

    internal static void Report(string phase, string step, int done, int total, string? detail = null)
    {
        var path = Environment.GetEnvironmentVariable(FileVariable);
        if (string.IsNullOrWhiteSpace(path)) return;

        try
        {
            var line = DateTime.Now.ToString("HH:mm:ss")
                       + $" +{ElapsedSec():F1}s {phase} {step} {done}/{total}"
                       + (string.IsNullOrEmpty(detail) ? string.Empty : " " + detail)
                       + Environment.NewLine;
            File.AppendAllText(path!, line);
        }
        catch
        {
            // 进度上报绝不影响求解。
        }
    }

    /// <summary>Phase2 逐需求节流上报（每 `APS_PROGRESS_EVERY` 条一次）。</summary>
    internal static void ReportDemandProgress(int processed, int total)
    {
        var every = 2000;
        var raw = Environment.GetEnvironmentVariable("APS_PROGRESS_EVERY");
        if (int.TryParse(raw, out var e) && e > 0) every = e;
        if (processed % every != 0 && processed != total) return;
        Report("Phase2", "Demands", processed, total);
    }
}
