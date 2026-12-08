using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using LPS.APS.Scheduling.Solvers;
using LPS.APS.Shared.Models;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **K07 小型热路径基准**（v1.31 §6）：固定输入、固定预热，报告调用量/中位/P95/波动/每调用分配。
///
/// <para>只测 `SlotSearch.FindSlots` 的找槽路径；不做跨资源择优、不触库、不长跑。
/// 结果写 `D:\tmp\k07_slot_bench.txt`（构建工装证据，不参与断言门禁）；
/// 断言只核**确定性结论**（每档都有合法候选），不核墙钟阈值（避免机器抖动假红）。</para>
/// </summary>
public class K07SlotBenchmarkTests
{
    private const int ResourceId = 1;
    private const int Dept = 100;
    private const string Stage = "STAGE1";
    private const string Op = "OP10";

    [Fact]
    public void 固定输入_找槽热路径_中位与分配()
    {
        var d0 = new DateTime(2026, 12, 1, 8, 0, 0);

        // 30 个工作日窗（8:00–17:00，9h），每天两段确定性占用（10–11、14–15）。
        var calendar = new List<TimeWindow>();
        var entries = new List<SlotOccupancyEntry>();
        for (var day = 0; day < 30; day++)
        {
            var baseDay = d0.AddDays(day);
            calendar.Add(new TimeWindow(baseDay, baseDay.AddHours(9)));
            entries.Add(new SlotOccupancyEntry
            {
                Window = new TimeWindow(baseDay.AddHours(2), baseDay.AddHours(3)),
                MaterialId = 11,
                TaskId = $"O{day}-A"
            });
            entries.Add(new SlotOccupancyEntry
            {
                Window = new TimeWindow(baseDay.AddHours(6), baseDay.AddHours(7)),
                MaterialId = 12,
                TaskId = $"O{day}-B"
            });
        }

        var calendars = new Dictionary<int, List<TimeWindow>> { [ResourceId] = calendar };
        var occupancy = new Dictionary<int, List<SlotOccupancyEntry>> { [ResourceId] = entries };

        var exact = new Dictionary<SetupOptimizer.SetupExactKey, decimal>
        {
            [new(Dept, Stage, Op, ResourceId, 11, 2)] = 30m,
            [new(Dept, Stage, Op, ResourceId, 12, 2)] = 45m
        };
        var setup = new SlotSetupContext
        {
            OperationCode = Op,
            ProductionDepartmentId = Dept,
            StageCode = Stage,
            ToMaterialId = 2,
            ExactRules = exact,
            DefaultRules = new Dictionary<SetupOptimizer.SetupDefaultKey, decimal>()
        };

        var cases = new (string Name, int MaxCandidates, bool WithSetup)[]
        {
            ("Max1", 1, false),
            ("Max2", 2, false),
            ("Max4", 4, false),
            ("Max2+Setup", 2, true)
        };

        const int warmup = 50;
        const int samples = 1000;
        var lines = new List<string>
        {
            $"K07 SlotSearch 基准  {DateTime.Now:O}",
            $"输入：1 资源 / 30 工作日窗(8–17h) / 60 占用块 / 需求 2h / 预热 {warmup} / 样本 {samples}",
            $"运行时：{Environment.Version}  OS={Environment.OSVersion}  CPU={Environment.ProcessorCount} 核",
            "档位\t中位µs\tP95µs\t标准差µs\t每调用分配B\t末次候选数"
        };

        foreach (var (name, maxCandidates, withSetup) in cases)
        {
            var request = new SlotRequest
            {
                DurationHours = 2m,
                ResourceIds = new[] { ResourceId },
                EarliestStart = d0,
                SearchEnd = d0.AddDays(30),
                Direction = SlotDirection.Forward,
                MaxCandidatesPerResource = maxCandidates
            };

            SlotResult? last = null;
            for (var i = 0; i < warmup; i++)
            {
                last = SlotSearch.FindSlots(request, calendars, occupancy, withSetup ? setup : null);
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            var ticks = new List<long>(samples);
            var sw = new Stopwatch();
            var allocBefore = GC.GetAllocatedBytesForCurrentThread();

            for (var i = 0; i < samples; i++)
            {
                sw.Restart();
                last = SlotSearch.FindSlots(request, calendars, occupancy, withSetup ? setup : null);
                sw.Stop();
                ticks.Add(sw.Elapsed.Ticks);
            }

            var allocPerCall = (GC.GetAllocatedBytesForCurrentThread() - allocBefore) / (double)samples;

            ticks.Sort();
            var medianTicks = ticks[samples / 2];
            var p95Ticks = ticks[(int)(samples * 0.95)];
            var mean = ticks.Average();
            var std = Math.Sqrt(ticks.Sum(t => (t - mean) * (t - mean)) / samples);
            var toUs = 1_000_000.0 / Stopwatch.Frequency;

            var candidateCount = last?.PerResource.Sum(r => r.Candidates.Count) ?? 0;
            lines.Add($"{name}\t{medianTicks * toUs:F1}\t{p95Ticks * toUs:F1}\t{std * toUs:F1}\t{allocPerCall:F0}\t{candidateCount}");

            // 确定性门禁：该输入下每档都必须有合法候选（不核墙钟）。
            Assert.True(last is not null && last.HasLegalCandidate, $"{name} 应有合法候选");
        }

        var path = Path.Combine(Path.GetTempPath(), "k07_slot_bench.txt");
        File.WriteAllLines(path, lines);
    }
}
