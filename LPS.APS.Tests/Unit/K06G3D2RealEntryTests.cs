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
/// **G3：D2 两个真实样本的完整 `DomainSolveRequest` 走实际入口 P1–P5**
/// （2号位 2026-12-09 交付，`数据01/`，SHA256 已逐份核对）。
///
/// <para>与 <see cref="K06G3D2RealSampleTests"/> 的区别：那一组只喂「判定必需的最小字段」并明确
/// 不冒充入口级；本组把 4.8 MB / 6.8 MB 的完整投影**整份反序列化**后交给
/// <see cref="FiniteCapacitySolver.SolveAsync"/>，是真正的入口级执行。</para>
///
/// <list type="bullet">
///   <item>`D2_sample_MISSING_order15880281.json` — 4,866,474 B，`062a623a…`
///     （订单 15880281 / PI 16516834 / 物料 909821 / BJ_MACH，批次策略缺失）；</item>
///   <item>`D2_sample_UNAVAILABLE_order15810535.json` — 6,841,048 B，`d1bd6c66…`
///     （订单 15810535 / PI 17380142 / 物料 314450，`StartStageCode` 为空串）。</item>
/// </list>
///
/// <para>入口：设 `APS_D2_MISSING_JSON` / `APS_D2_UNAVAILABLE_JSON`；未设则跳过。</para>
/// </summary>
public sealed class K06G3D2RealEntryTests
{
    private const string MissingEnv = "APS_D2_MISSING_JSON";
    private const string UnavailableEnv = "APS_D2_UNAVAILABLE_JSON";

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    private readonly ITestOutputHelper _output;

    public K06G3D2RealEntryTests(ITestOutputHelper output) => _output = output;

    // ── 样本一：批次策略 MISSING ──────────────────────────────────────────

    [Fact]
    public async Task D2_MISSING_15880281_完整DTO走P1到P5()
    {
        var request = Load(MissingEnv);
        if (request is null) return;

        // 样本事实自检：单需求、PI 16516834、物料 909821、无批次策略行。
        var demand = Assert.Single(request.LogicalProductionDemands);
        Assert.Equal(15880281L, demand.OrderId);
        Assert.Equal("16516834", demand.ProductionInstructionNo);
        Assert.Equal(909821, demand.MaterialId);

        var result = await Run("MISSING 15880281", request);

        // 硬约束：无论排下还是未排，量必须守恒，且不得出现技术异常。
        AssertConservation(request, result);

        // 实测：样本无 Batch Policy 行、且 16516834 无 Stage 合法自由量上下文
        // （XC 位置未归任何 Stage，PiStageQuantityBaselines=0 行）⇒ B-010 兜底前置不成立，
        // 按契约「显式未满足」整条未排，不得以 PI Remaining 冒充 Stage 自由量。
        Assert.Empty(result.FinalTasks);
        var uns = Assert.Single(result.UnscheduledTasks);
        Assert.Equal("999725_2318", uns.DraftId);
        Assert.Equal(1m, uns.UnscheduledQty);
        Assert.Equal("BATCH_POLICY_MISSING", uns.Reason);
        Assert.Contains(result.SolveTraceNotes ?? Array.Empty<SolveTraceNote>(),
            n => n.Key == "999725_2318"
                 && n.Message.Contains("PI_LEGAL_QTY_CONTRACT_PENDING", StringComparison.Ordinal));
    }

    // ── 样本二：批次策略 UNAVAILABLE（StartStageCode 为空串）──────────────

    [Fact]
    public async Task D2_UNAVAILABLE_15810535_完整DTO走P1到P5()
    {
        var request = Load(UnavailableEnv);
        if (request is null) return;

        var demand = Assert.Single(request.LogicalProductionDemands);
        Assert.Equal(15810535L, demand.OrderId);
        Assert.Equal("17380142", demand.ProductionInstructionNo);
        Assert.Equal(314450, demand.MaterialId);
        Assert.True(string.IsNullOrEmpty(demand.StartStageCode),
            $"样本应为空串 StartStageCode，实为 '{demand.StartStageCode}'");

        var result = await Run("UNAVAILABLE 15810535", request);

        AssertConservation(request, result);

        // 实测：StartStageCode 空串 ⇒ 业务键解析出的 Dept=null，
        // `BatchPolicyStates` 未覆盖该键 ⇒ 状态「不可获得」。
        // 按 0号位 2026-10-13 §3.3：不得当 MISSING、不启 Q_C、不得静默失需求 ⇒ 记未排、净量保留。
        Assert.Empty(result.FinalTasks);
        var uns = Assert.Single(result.UnscheduledTasks);
        Assert.Equal("999725_1", uns.DraftId);
        Assert.Equal(1m, uns.UnscheduledQty);
        Assert.Equal("BATCH_POLICY_STATE_UNAVAILABLE", uns.Reason);
        Assert.Contains(result.SolveTraceNotes ?? Array.Empty<SolveTraceNote>(),
            n => n.Key == "999725_1"
                 && n.Message.Contains("不得直接当 MISSING", StringComparison.Ordinal));
    }

    // ─────────────────────────────────────────────────────────────────────

    private static DomainSolveRequest? Load(string env)
    {
        var path = Environment.GetEnvironmentVariable(env);
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        var request = JsonSerializer.Deserialize<DomainSolveRequest>(File.ReadAllBytes(path), Options);
        Assert.NotNull(request);
        return request;
    }

    private async Task<DomainSolveResult> Run(string label, DomainSolveRequest request)
    {
        using var scope = SolverDiagnostics.BeginScope();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = await new FiniteCapacitySolver().SolveAsync(request);
        sw.Stop();

        var tasks = result.FinalTasks;
        var uns = result.UnscheduledTasks;
        _output.WriteLine($"[D2 {label}] Success={result.Success} Msg={result.ErrorMessage}");
        _output.WriteLine($"[D2 {label}] FinalTasks={tasks.Count}  ΣQty={tasks.Sum(t => t.Quantity):G29}  "
                          + $"Unscheduled={uns.Count}  ΣU={uns.Sum(u => u.UnscheduledQty):G29}");
        _output.WriteLine($"[D2 {label}] 耗时 {sw.ElapsedMilliseconds} ms  Phase2={scope.Counters.Phase2Ms} ms  "
                          + $"Phase5={scope.Counters.Phase5Ms} ms");
        foreach (var u in uns)
        {
            _output.WriteLine($"[D2 {label}] U: {u.DraftId}={u.UnscheduledQty:G29}  原因={u.Reason}");
        }
        foreach (var t in tasks.Take(20))
        {
            _output.WriteLine($"[D2 {label}] T: {t.SourceDraftId}/{t.StageCode}/{t.OperationCode} "
                              + $"qty={t.Quantity:G29} res={t.ResourceId} "
                              + $"[{t.PlannedStartTime:yyyy-MM-dd HH:mm},{t.PlannedEndTime:yyyy-MM-dd HH:mm}]");
        }
        foreach (var n in (result.SolveTraceNotes ?? Array.Empty<SolveTraceNote>()).Take(15))
        {
            _output.WriteLine($"[D2 {label}] note {n.Key}:{n.ReasonCode}:{n.Message}");
        }

        return result;
    }

    /// <summary>Σ份额 + ΣU = Σ声明净量（按需求键）；成功时不得有未解释的缺口。</summary>
    private static void AssertConservation(DomainSolveRequest request, DomainSolveResult result)
    {
        var tasks = result.FinalTasks;
        foreach (var demand in request.LogicalProductionDemands)
        {
            var share = result.AllocationShares
                .Where(s => tasks.Any(t => t.FinalDraftId == s.FinalDraftId
                                           && t.SourceDraftId == demand.LogicalDemandKey))
                .Sum(s => s.ComponentQty);
            var u = result.UnscheduledTasks
                .Where(x => x.DraftId == demand.LogicalDemandKey)
                .Sum(x => x.UnscheduledQty);
            Assert.Equal(demand.NetOutputQty, share + u);
        }
    }
}
