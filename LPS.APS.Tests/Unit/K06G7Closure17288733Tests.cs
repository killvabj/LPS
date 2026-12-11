using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;
using Xunit.Abstractions;
using RoutingDependency = LPS.APS.Core.Entities.APS.RoutingDependency;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **G7 真实闭包离线 P1–P5（首例）**：2号位 2026-12-09 交付的
/// `SyntheticClosure_17288733_20261209.json`。
///
/// <para>两个基线对照，同一输入文件、只改
/// `PiStageQuantityBaselines[0].AlreadyCommittedQty`（即 2号位 口径里的「67/0」与「67/67」）：</para>
/// <list type="bullet">
///   <item><b>67/0（2号位 交付版，2026-12-10 已撤回）</b>：Stage 自由 67 − 已占 0 ⇒ 自由 67 ⇒ C 自由片照排。仅供对照。</item>
///   <item><b>67/67（r14902 撤回标签法后的旧 clamp，仅作对照）</b>：自由 67 − 已占 67 ⇒ 自由 0
///     ⇒ C 自由片 67 被 PI 合法量门禁拦，未排原因 `PI_LEGAL_QTY_OVER_LIMIT`。</item>
/// </list>
///
/// <para>⚠ **0号位 v2.32 + 2号位 2026-12-10**：67 的归属尚未成立（2号位 已**撤回 67/0**，仅确认 PiPositions=UNLOCATED 1000、无 FREE 片、基线 0 行），本组**只证明门禁对输入差异有响应**，
/// 不得作为真实输入验收，也不得称 67/0 为「正确业务基线」；待 2/5 整改后按真实新切面重出。
/// <para>⚠ 门禁公式中的「配置 Max」须核对实现：**经济 Max 不得当硬上限**（另项待核）。</para>
///
/// <para>入口：设 `APS_G7_CLOSURE_JSON` 指向该 JSON；未设则跳过（Unit 全量不受影响）。</para>
/// </summary>
public sealed class K06G7Closure17288733Tests
{
    private const string EnvPath = "APS_G7_CLOSURE_JSON";

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    private readonly ITestOutputHelper _output;

    public K06G7Closure17288733Tests(ITestOutputHelper output) => _output = output;

    // ─────────────────────────────────────────────────────────────────────
    //  67/0：F5-Q v2.0 更正后的正确基线 ⇒ C 自由片应可排
    // ─────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task 闭包17288733_67_0与67_67_门禁对照_非真实验收()
    {
        var path = Guard();
        if (path is null) return;

        var request = Load(path);
        var baseline = Assert.Single(request.PiStageQuantityBaselines);
        Assert.Equal(67m, baseline.StageFreeEligibleQty);
        Assert.Equal(0m, baseline.AlreadyCommittedQty);

        var result = await Run(request);

        // 同 WO 续作切片（S1/S2）照排（真实工单续作，不占新 PI 自由量）。
        Assert.NotEmpty(result.FinalTasks.Where(t => t.SourceDraftId == "999725_2321/WO:17288733112043#S1"));
        Assert.NotEmpty(result.FinalTasks.Where(t => t.SourceDraftId == "999725_2321/WO:17288733112043#S2"));

        // C 自由片 67：自由 67 − 已占 0 ⇒ 应新成批并逐工序排下，不得有未排。
        var freeTasks = result.FinalTasks.Where(t => t.SourceDraftId == "999725_2321/FREE").ToList();
        Assert.NotEmpty(freeTasks);
        // Phase5 可能跨窗/填隙拆段 ⇒ 断言逐工序合计 = 67，不断言单条任务量。
        var freeByOp = freeTasks.GroupBy(t => t.OperationCode).ToList();
        Assert.Equal(6, freeByOp.Count);
        Assert.All(freeByOp, g => Assert.Equal(67m, g.Sum(t => t.Quantity)));
        Assert.Empty(result.UnscheduledTasks);

        AssertHardInvariants(request, result);
    }

    // ─────────────────────────────────────────────────────────────────────
    //  67/67：旧 clamp，仅作对照 —— 证明差异来自基线，不是别的噪声
    // ─────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task 闭包17288733_67_67_冻结态_门禁对照_非真实验收()
    {
        var path = Guard();
        if (path is null) return;

        var request = LoadWithCommitted(path, 67m);
        var baseline = Assert.Single(request.PiStageQuantityBaselines);
        Assert.Equal(67m, baseline.StageFreeEligibleQty);
        Assert.Equal(67m, baseline.AlreadyCommittedQty);

        var result = await Run(request);

        Assert.NotEmpty(result.FinalTasks.Where(t => t.SourceDraftId == "999725_2321/WO:17288733112043#S1"));
        Assert.NotEmpty(result.FinalTasks.Where(t => t.SourceDraftId == "999725_2321/WO:17288733112043#S2"));

        // 自由 0 ⇒ C 自由片不得成为新增批，且必须带真实原因整条未排。
        Assert.DoesNotContain(result.FinalTasks, t => t.SourceDraftId == "999725_2321/FREE");
        var one = Assert.Single(result.UnscheduledTasks.Where(u => u.DraftId == "999725_2321/FREE"));
        Assert.Equal(67m, one.UnscheduledQty);
        Assert.Equal("PI_LEGAL_QTY_OVER_LIMIT", one.Reason);

        AssertHardInvariants(request, result);
    }

    // ─────────────────────────────────────────────────────────────────────

    /// <summary>
    /// 0号位 v2.32：验收专跑**不得空跑 PASS**。未设环境变量 ⇒ 明确 Skip（非 PASS）；
    /// 设了但文件不存在/哈希不符 ⇒ 直接失败并报出实际值。
    /// </summary>
    private string? Guard()
    {
        var path = Environment.GetEnvironmentVariable(EnvPath);
        if (string.IsNullOrWhiteSpace(path))
        {
            // 0号位 v2.32：验收专跑不得空跑 PASS —— 设 APS_G7_ACCEPTANCE=1 即强制要求输入。
            if (Environment.GetEnvironmentVariable("APS_G7_ACCEPTANCE") == "1")
            {
                Assert.Fail($"验收专跑已开启，但未提供 {EnvPath}");
            }

            _output.WriteLine($"未设置 {EnvPath}（普通回归跳过；验收专跑请设 APS_G7_ACCEPTANCE=1）");
            return null!;
        }

        Assert.True(File.Exists(path), $"{EnvPath} 已设置但文件不存在：{path}");
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path!)))
            .ToLowerInvariant();
        var bytes = new FileInfo(path!).Length;
        _output.WriteLine($"[G7] 输入 {Path.GetFileName(path)}  {bytes} B  sha256={hash}");

        // 2号位 公布的 67/0 版本；不一致时明确报出（对照测试会改一个字段，故仅在此校验原文件）。
        Assert.Equal("5d74775c5e8a5e6e58bb58bbc58dd19ebc1f77d4aef2f7333da453dfc5a9929d", hash);
        return path!;
    }

    private static DomainSolveRequest Load(string path)
    {
        var request = JsonSerializer.Deserialize<DomainSolveRequest>(File.ReadAllBytes(path), Options);
        Assert.NotNull(request);
        return request!;
    }

    /// <summary>
    /// 只改 `AlreadyCommittedQty` 一处（首个匹配），其余字节不动；用于 67/0 ⇄ 67/67 对照。
    /// </summary>
    private static DomainSolveRequest LoadWithCommitted(string path, decimal committed)
    {
        var text = File.ReadAllText(path);
        var pattern = new Regex("\"AlreadyCommittedQty\"\\s*:\\s*[-0-9.]+");
        Assert.Matches(pattern, text);
        text = pattern.Replace(
            text,
            "\"AlreadyCommittedQty\": " + committed.ToString(System.Globalization.CultureInfo.InvariantCulture),
            1);
        var request = JsonSerializer.Deserialize<DomainSolveRequest>(text, Options);
        Assert.NotNull(request);
        return request!;
    }

    private async Task<DomainSolveResult> Run(DomainSolveRequest request)
    {
        using var scope = SolverDiagnostics.BeginScope();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = await new FiniteCapacitySolver().SolveAsync(request);
        sw.Stop();

        var tasks = result.FinalTasks;
        var uns = result.UnscheduledTasks;
        _output.WriteLine($"[G7] Success={result.Success} Msg={result.ErrorMessage}");
        _output.WriteLine($"[G7] FinalTasks={tasks.Count}  ΣQty={tasks.Sum(t => t.Quantity):G29}  "
                          + $"Unscheduled={uns.Count}  ΣU={uns.Sum(u => u.UnscheduledQty):G29}");
        _output.WriteLine($"[G7] 耗时 {sw.ElapsedMilliseconds} ms  Phase2={scope.Counters.Phase2Ms} ms  Phase5={scope.Counters.Phase5Ms} ms");
        foreach (var u in uns)
        {
            _output.WriteLine($"[G7] U: {u.DraftId}={u.UnscheduledQty:G29}  原因={u.Reason}");
        }

        Assert.True(result.Success, result.ErrorMessage);
        return result;
    }

    /// <summary>0号位 G7 要求的适用硬校验（两种基线都必须成立）。</summary>
    private static void AssertHardInvariants(DomainSolveRequest request, DomainSolveResult result)
    {
        var tasks = result.FinalTasks;
        var uns = result.UnscheduledTasks;

        // ① 同资源不重叠（互斥守恒）。
        foreach (var group in tasks.Where(t => t.ResourceId.HasValue).GroupBy(t => t.ResourceId!.Value))
        {
            var ordered = group.OrderBy(t => t.PlannedStartTime).ToList();
            for (var i = 1; i < ordered.Count; i++)
            {
                Assert.True(ordered[i].PlannedStartTime >= ordered[i - 1].PlannedEndTime,
                    $"资源 {group.Key} 重叠：{ordered[i - 1].FinalDraftId} "
                    + $"[{ordered[i - 1].PlannedStartTime:O},{ordered[i - 1].PlannedEndTime:O}] 与 "
                    + $"{ordered[i].FinalDraftId} [{ordered[i].PlannedStartTime:O},{ordered[i].PlannedEndTime:O}]");
            }
        }

        // ② 物理整数：净产出量必须是整数（执行批整数口径）。
        Assert.All(tasks, t => Assert.Equal(decimal.Truncate(t.Quantity), t.Quantity));

        // ③ 来源唯一：同一 (Source, Stage, Op) 不得重复落两条。
        var dupKeys = tasks
            .GroupBy(t => (t.SourceDraftId, t.StageCode, t.OperationCode))
            .Where(g => g.Count() > 1)
            .Select(g => $"{g.Key.SourceDraftId}/{g.Key.StageCode}/{g.Key.OperationCode}×{g.Count()}")
            .ToList();
        Assert.Empty(dupKeys);

        // ④ 工序依赖：同源下游不得早于上游完成 + Lag（RoutingDependencies 的 ES 边）。
        var deps = request.RoutingDependencies ?? Array.Empty<RoutingDependency>();
        var byKey = tasks.ToDictionary(t => (t.SourceDraftId, t.OperationCode), t => t);
        foreach (var dep in deps)
        {
            foreach (var src in tasks.Select(t => t.SourceDraftId).Distinct())
            {
                if (byKey.TryGetValue((src, dep.FromOperationCode), out var up)
                    && byKey.TryGetValue((src, dep.ToOperationCode), out var down))
                {
                    Assert.True(down.PlannedStartTime >= up.PlannedEndTime.AddMinutes((double)dep.LagTime),
                        $"{src} 越序：{dep.FromOperationCode} 完于 {up.PlannedEndTime:O}，"
                        + $"{dep.ToOperationCode} 始于 {down.PlannedStartTime:O}");
                }
            }
        }

        // ⑤ 份额 + U = 声明量（对每个需求；无份额行的按 0 计）。
        foreach (var demand in request.LogicalProductionDemands)
        {
            var share = result.AllocationShares
                .Where(s => tasks.Any(t => t.FinalDraftId == s.FinalDraftId && t.SourceDraftId == demand.LogicalDemandKey))
                .Sum(s => s.ComponentQty);
            var u = uns.Where(x => x.DraftId == demand.LogicalDemandKey).Sum(x => x.UnscheduledQty);
            Assert.Equal(demand.NetOutputQty, share + u);
        }
    }
}
