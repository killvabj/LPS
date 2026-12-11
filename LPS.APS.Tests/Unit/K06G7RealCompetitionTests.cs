using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;
using Xunit.Abstractions;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **G7 真实竞争闭包**（0号位 v2.32：用既有真实文件，不要求 2号位 另导 JSON）。
///
/// <para>输入：从 PV999597（682 需求真实请求）裁出的竞争闭包 ——
/// 子件物料 682052：需求合计 12,532、供给合计 11,193、**缺口 1,339**；
/// 240 个父需求争用同一子件供给。</para>
///
/// <para>入口：`APS_G7_REAL_SLICE` 指向 JSON；未设则跳过。设了但文件不存在/解析失败 ⇒ 失败。</para>
/// </summary>
public sealed class K06G7RealCompetitionTests
{
    private const string EnvPath = "APS_G7_REAL_SLICE";

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    private readonly ITestOutputHelper _output;

    public K06G7RealCompetitionTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public async Task 真实竞争闭包_682052缺口1339_P1到P5守恒且不重复消费()
    {
        var path = Environment.GetEnvironmentVariable(EnvPath);
        if (string.IsNullOrWhiteSpace(path))
        {
            _output.WriteLine($"未设置 {EnvPath}，跳过。");
            return;
        }

        Assert.True(File.Exists(path), $"{EnvPath} 指向的文件不存在：{path}");
        var request = JsonSerializer.Deserialize<DomainSolveRequest>(File.ReadAllBytes(path!), Options);
        Assert.NotNull(request);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = await new FiniteCapacitySolver().SolveAsync(request!);
        sw.Stop();

        _output.WriteLine($"[G7-REAL] Success={result.Success} Msg={result.ErrorMessage}");
        _output.WriteLine($"[G7-REAL] FinalTasks={result.FinalTasks.Count}  "
                          + $"ΣQty={result.FinalTasks.Sum(t => t.Quantity):G29}  "
                          + $"Unscheduled={result.UnscheduledTasks.Count}  "
                          + $"ΣU={result.UnscheduledTasks.Sum(u => u.UnscheduledQty):G29}  耗时 {sw.ElapsedMilliseconds} ms");
        foreach (var u in result.UnscheduledTasks.Take(10))
        {
            _output.WriteLine($"[G7-REAL] U: {u.DraftId}={u.UnscheduledQty:G29} {u.Reason}");
        }

        // 重叠排查：同一资源上是否有两条 Task 起止完全相同（重复记账信号）。
        var dupIntervals = result.FinalTasks
            .Where(t => t.ResourceId.HasValue)
            .GroupBy(t => (t.ResourceId!.Value, t.PlannedStartTime, t.PlannedEndTime))
            .Where(g => g.Count() > 1)
            .Take(5)
            .ToList();
        _output.WriteLine($"[G7-REAL] 同资源同起止的任务组数（前5）: {dupIntervals.Count}");
        foreach (var g in dupIntervals)
        {
            _output.WriteLine($"[G7-REAL]   资源 {g.Key.Value} [{g.Key.PlannedStartTime:O},{g.Key.PlannedEndTime:O}] "
                              + string.Join(" | ", g.Select(t => $"{t.FinalDraftId}/{t.SourceDraftId}/{t.OperationCode}")));
        }

        var dupIds = result.FinalTasks.GroupBy(t => t.FinalDraftId).Where(g => g.Count() > 1).Count();
        _output.WriteLine($"[G7-REAL] 重复 FinalDraftId 组数: {dupIds}");

        // 硬不变量：同一资源上非零时长任务不得重叠。
        var overlaps = 0;
        foreach (var g in result.FinalTasks.Where(t => t.ResourceId.HasValue).GroupBy(t => t.ResourceId!.Value))
        {
            var ordered = g.Where(t => t.PlannedEndTime > t.PlannedStartTime)
                           .OrderBy(t => t.PlannedStartTime).ToList();
            for (var i = 1; i < ordered.Count; i++)
            {
                if (ordered[i].PlannedStartTime < ordered[i - 1].PlannedEndTime)
                {
                    if (overlaps < 3)
                    {
                        _output.WriteLine($"[G7-REAL] 重叠 资源{g.Key}: {ordered[i - 1].SourceDraftId}/{ordered[i - 1].OperationCode} "
                                          + $"[{ordered[i - 1].PlannedStartTime:O},{ordered[i - 1].PlannedEndTime:O}) 与 "
                                          + $"{ordered[i].SourceDraftId}/{ordered[i].OperationCode} [{ordered[i].PlannedStartTime:O},{ordered[i].PlannedEndTime:O})");
                    }
                    overlaps++;
                }
            }
        }

        _output.WriteLine($"[G7-REAL] 同资源重叠对数: {overlaps}");
        _output.WriteLine($"[G7-REAL] 跨物料时序校正耗时: {PhaseFiveCompression.LastCrossMaterialRepairMs:F0} ms");
        Assert.Equal(0, overlaps);

        // 未排根因分布（结构化 Trace 的 ReasonCode 即第一拒绝/最终根因）。
        var rootDist = result.UnscheduledTasks
            .Select(u => (result.SolveTraceNotes ?? Array.Empty<SolveTraceNote>())
                .FirstOrDefault(n => n.Key == u.DraftId && n.ReasonCode.StartsWith("P2_", StringComparison.Ordinal))
                ?.ReasonCode ?? "<无结构化根因>")
            .GroupBy(x => x)
            .OrderByDescending(g => g.Count());
        foreach (var g in rootDist)
        {
            _output.WriteLine($"[G7-REAL] 根因 {g.Key}: {g.Count()}");
        }

        // 未排原因追溯：前 3 条未排需求的 Trace 说明（判定出口码是否与真实根因一致）。
        foreach (var u in result.UnscheduledTasks.Take(3))
        {
            foreach (var n in (result.SolveTraceNotes ?? Array.Empty<SolveTraceNote>())
                         .Where(n => n.Key == u.DraftId).Take(3))
            {
                _output.WriteLine($"[G7-REAL] note {u.DraftId} {n.ReasonCode}: {n.Message}");
            }
        }

        Assert.True(result.Success, result.ErrorMessage);

        // 守恒口径（0号位 v2.32：不能只看总和，但也不能把合批当丢需求）：
        //   ① 全局：Σ份额 + ΣU = Σ声明量；
        //   ② 逐需求：声明>0 而 share/u 全 0 ⇒ 必须有 `P5_DEMAND_UNACCOUNTED` 说明，否则视为静默丢需求。
        //   注：`AllocationShares` 的 ComponentQty 是**整 Task 合计**（合批后承载多需求），
        //   按需求逐行求和会重复计入 ⇒ 不做逐需求等式断言。
        var tasks = result.FinalTasks;
        var totalDeclared = request!.LogicalProductionDemands.Sum(d => d.NetOutputQty);
        var totalShare = result.AllocationShares.Sum(s => s.ComponentQty);
        var totalU = result.UnscheduledTasks.Sum(u => u.UnscheduledQty);
        Assert.Equal(totalDeclared, totalShare + totalU);

        var mismatches = new System.Collections.Generic.List<string>();
        foreach (var demand in request.LogicalProductionDemands)
        {
            var share = result.AllocationShares
                .Where(s => tasks.Any(t => t.FinalDraftId == s.FinalDraftId
                                           && t.SourceDraftId == demand.LogicalDemandKey))
                .Sum(s => s.ComponentQty);
            var u = result.UnscheduledTasks
                .Where(x => x.DraftId == demand.LogicalDemandKey)
                .Sum(x => x.UnscheduledQty);
            if (share == 0m && u == 0m && demand.NetOutputQty > 0m)
            {
                var explained = (result.SolveTraceNotes ?? Array.Empty<SolveTraceNote>())
                    .Any(n => n.Key == demand.LogicalDemandKey
                              && n.ReasonCode == "P5_DEMAND_UNACCOUNTED");
                if (!explained)
                {
                    mismatches.Add($"{demand.LogicalDemandKey}: 声明={demand.NetOutputQty:G29} 无 Task 无 U 无说明");
                }
            }
        }

        foreach (var m in mismatches.Take(10))
        {
            _output.WriteLine("[G7-REAL] 静默丢需求: " + m);
        }

        Assert.Empty(mismatches);
    }
}
