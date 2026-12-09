using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using Xunit;
using LPS.APS.Tests.Integration;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// 【1号位 · 2026-12-08】运行中采样器的**全槽旁路**（`&lt;live&gt;.slots.csv`）自检。
///
/// <para><b>为什么必须测</b>：PV999726 收尾 200 s 实测 `hs_batch_trial` = 130,705 ms，
/// 而主表已打印的子槽合计只有 8,657 ms（6.6%）。剩下 93.4% **不是没有埋点** ——
/// `DemandSchedule` / `TrialPrep` / `PrepIndex` / `BatchAdopt` 等槽早就在计量，只是主表没列。
/// 旁路表把**全部** `Hotspot` 常量按拍落盘，下一次跑批就能直接回答「谁在涨」。</para>
///
/// <para><b>测什么</b>：① 旁路文件真的被建出来；② 表头固定为 `elapsed_s,slot,ms,calls`；
/// ③ 每一拍覆盖全部槽（数量 = 反射枚举的常量数，新增槽自动纳入）；
/// ④ 关键槽（`BatchPlanTrial` / `DemandSchedule` / `CloneShares` / `TrialPrep`）在列；
/// ⑤ 数值可解析且非负。</para>
///
/// <para><b>边界</b>：本类只读采样器输出，不触碰任何求解器状态、不连库。</para>
/// </summary>
public class K06HotspotSidecarSamplerTests
{
    private const string SidecarHeader = "elapsed_s,slot,ms,calls";

    [Fact(DisplayName = "全槽旁路_每拍覆盖全部Hotspot槽且关键槽在位")]
    public void 全槽旁路_每拍覆盖全部Hotspot槽且关键槽在位()
    {
        var csvPath = Path.Combine(Path.GetTempPath(), $"aps-slot-sidecar-test-{Guid.NewGuid():N}.csv");
        var sidecarPath = csvPath + ".slots.csv";

        try
        {
            var counters = new LPS.APS.Scheduling.Solvers.SolverDiagnostics.Counters
            {
                CurrentPhase = "Phase2",
                Phase2DemandsTotal = 100,
                Phase2DemandsProcessed = 10,
            };

            using (var sampler = new RealDomainFullRunTest.SolverLiveSampler(
                       counters, csvPath, TimeSpan.FromMilliseconds(150)))
            {
                sampler.StartCore();
                Thread.Sleep(600);
                sampler.Stop();
            }

            Assert.True(File.Exists(sidecarPath), $"旁路表没有落盘：{sidecarPath}");

            var lines = File.ReadAllLines(sidecarPath).Where(l => l.Length > 0).ToArray();
            Assert.True(lines.Length > 1, "旁路表只有表头，说明一拍都没写");
            Assert.Equal(SidecarHeader, lines[0]);

            // 期望槽数 = `Hotspot` 里 int 常量的个数（反射口径与实现同源，新增槽自动计入）。
            var expectedSlots = typeof(LPS.APS.Scheduling.Solvers.SolverDiagnostics.Hotspot)
                .GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
                .Count(f => f.IsLiteral && f.FieldType == typeof(int));
            Assert.True(expectedSlots >= 85, $"Hotspot 槽数异常：{expectedSlots}");

            var inv = CultureInfo.InvariantCulture;
            var rows = lines.Skip(1).Select(l => l.Split(',')).ToArray();
            foreach (var row in rows)
            {
                Assert.Equal(4, row.Length);
            }

            // 按 elapsed_s 分组 ⇒ 每组必须覆盖全部槽（漏槽 = 旁路表有洞）。
            var perBeat = rows
                .GroupBy(r => r[0])
                .Select(g => g.Select(r => r[1]).Distinct().Count())
                .ToArray();
            Assert.All(perBeat, n => Assert.Equal(expectedSlots, n));

            // 关键槽必须在位：① 容器 `DemandSchedule`（主表从来没打印过它）
            //                  ② 外层 `BatchPlanTrial`  ③ 原本只打印了次数没打印毫秒的 `CloneShares`
            var names = rows.Select(r => r[1]).ToHashSet(StringComparer.Ordinal);
            Assert.Contains("DemandSchedule", names);
            Assert.Contains("BatchPlanTrial", names);
            Assert.Contains("CloneShares", names);
            Assert.Contains("TrialPrep", names);

            foreach (var row in rows)
            {
                Assert.True(double.Parse(row[2], inv) >= 0d, $"ms 必须可解析且非负：{string.Join(',', row)}");
                Assert.True(long.Parse(row[3], inv) >= 0L, $"calls 必须可解析且非负：{string.Join(',', row)}");
            }
        }
        finally
        {
            foreach (var path in new[] { csvPath, sidecarPath })
            {
                try
                {
                    File.Delete(path);
                }
                catch
                {
                    // 清理失败不影响结论
                }
            }
        }
    }
}
