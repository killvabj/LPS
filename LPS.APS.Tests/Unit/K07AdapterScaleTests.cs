using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using LPS.APS.Scheduling.Solvers;
using LPS.APS.Shared.Models;
using Xunit;
using Xunit.Abstractions;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **K07 小基准：候选数 × 资源数**（v1.31 §6 / v2.16 §K07 的规模性验收）。
///
/// <para>不做时间断言（不同机器波动会制造假红）；只保证：(a) 20 资源 × 每资源 8 候选的
/// 结论全部正确；(b) 把实测耗时打到测试输出，供回执引用。</para>
///
/// <para>规模：20 台资源、每台 10 个既有占用块、每次搜索要 8 个候选、重复 100 轮
/// ⇒ 2,000 次「资源 × 搜索」。纯内存。</para>
/// </summary>
public class K07AdapterScaleTests
{
    private readonly ITestOutputHelper _output;

    public K07AdapterScaleTests(ITestOutputHelper output) => _output = output;

    private static readonly DateTime D0 = new(2026, 12, 4, 0, 0, 0);

    [Fact]
    public void 二十资源八候选_候选全部合法且给出实测耗时()
    {
        const int resourceCount = 20;
        const int occupancyPerResource = 10;
        const int maxCandidates = 8;
        const int rounds = 100;

        var calendars = new Dictionary<int, List<TimeWindow>>();
        var occupancy = new Dictionary<int, List<SlotOccupancyEntry>>();

        for (var rid = 1; rid <= resourceCount; rid++)
        {
            calendars[rid] = new List<TimeWindow> { new(D0, D0.AddHours(240)) };

            var entries = new List<SlotOccupancyEntry>();
            for (var i = 0; i < occupancyPerResource; i++)
            {
                // 每 20h 一个 10h 的占用块（产品身份取 i+1），留出 10h 空档供找槽。
                var start = D0.AddHours(i * 20);
                entries.Add(new SlotOccupancyEntry
                {
                    Window = new TimeWindow(start, start.AddHours(10)),
                    MaterialId = i + 1
                });
            }
            occupancy[rid] = entries;
        }

        var request = new SlotRequest
        {
            DurationHours = 2m,
            ResourceIds = Enumerable.Range(1, resourceCount).ToArray(),
            EarliestStart = D0.AddHours(10),
            Direction = SlotDirection.Forward,
            MaxCandidatesPerResource = maxCandidates
        };

        // 预热一轮（JIT / 首次分配不计入测量）。
        _ = K07SlotAdapter.LocateVerified(request, calendars, occupancy);

        var sw = Stopwatch.StartNew();
        for (var r = 0; r < rounds; r++)
        {
            var result = K07SlotAdapter.LocateVerified(request, calendars, occupancy);
            Assert.Equal(resourceCount, result.PerResource.Count);
        }
        sw.Stop();

        var perSearchUs = sw.Elapsed.TotalMilliseconds * 1000d / (rounds * resourceCount);
        _output.WriteLine(
            $"K07 小基准：{rounds} 轮 × {resourceCount} 资源 × 每资源 {maxCandidates} 候选"
            + $"（每资源 {occupancyPerResource} 个占用块）"
            + $" ⇒ 总耗时 {sw.Elapsed.TotalMilliseconds:F1} ms，"
            + $"单次资源搜索 {perSearchUs:F1} µs。");

        // 正确性：每台资源的结论都必须 Legal，且候选数不超过请求上限。
        var sample = K07SlotAdapter.LocateVerified(request, calendars, occupancy);
        Assert.All(sample.PerResource, rr =>
        {
            Assert.Equal(SlotOutcome.Legal, rr.Outcome);
            Assert.InRange(rr.Candidates.Count, 1, maxCandidates);
            Assert.All(rr.Candidates, c => Assert.True(c.Start >= request.EarliestStart));
        });
    }
}
