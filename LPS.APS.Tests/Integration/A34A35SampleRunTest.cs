using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using LPS.APS.Application.Extensions;
using LPS.APS.Application.Services;
using LPS.APS.BusinessRules.Extensions;
using LPS.APS.Core.Dto;
using LPS.APS.Engine.Data;
using LPS.APS.Engine.Extensions;
using LPS.APS.Scheduling.Extensions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using Xunit.Abstractions;

namespace LPS.APS.Tests.Integration;

/// <summary>
/// 【2号位 · A34/A35 隔离业务样本跑批】用一个**能过守门的小域**真实跑一遍主链，
/// 验证 `APS_DemandStageTimingResult` / `APS_DemandScheduleTechnicalIssue` 的真实写入。
///
/// <para><b>为什么单开一条</b>：`RunExistingPlanVersionAsync` 走 `scheduleRunId=0` ⇒ 截止时点回退为
/// 「现在」，会被供给快照新鲜度闸门 fail-closed（实测 2026-11-29：PV999642 因库存快照 11-27
/// 超过 24h 被拒），根本走不到落库段。本入口**带真实 RunId**，截止时点取 `ScheduleRun.DataCutoffTime`。</para>
///
/// <para><b>安全边界</b>：主链在落库前会 DELETE 目标 PV 的 Task/Pegging/Share（既有结构），
/// 所以**只允许点名一个可丢弃的小 PV**；本测试不碰 999633/999637，也不碰任何 ACTIVE 大域。</para>
///
/// <para><b>开门</b>：
/// <code>APS_A34SAMPLE=1 APS_A34SAMPLE_PV=999642 APS_A34SAMPLE_RUN=999539 \
/// dotnet test LPS.APS.Tests --filter FullyQualifiedName~A34A35SampleRunTest</code>
/// 默认跳过。</para>
/// </summary>
public class A34A35SampleRunTest
{
    private static string? Env(string name) => Environment.GetEnvironmentVariable(name);
    private static bool Enabled => string.Equals(Env("APS_A34SAMPLE"), "1", StringComparison.Ordinal);
    private static int PvId => int.TryParse(Env("APS_A34SAMPLE_PV"), out var v) && v > 0 ? v : 999642;
    private static int RunId => int.TryParse(Env("APS_A34SAMPLE_RUN"), out var v) && v > 0 ? v : 999539;
    private static long StrategyId => long.TryParse(Env("APS_A34SAMPLE_STRATEGY"), out var v) ? v : 1970L;

    private readonly ITestOutputHelper _output;
    public A34A35SampleRunTest(ITestOutputHelper output) => _output = output;

    /// <summary>
    /// **失败回滚验证**（0号位 2026-11-29 §九）：在 A34 已插入、A35 未插入处注入异常，
    /// 验证主落库事务整体回滚——目标 PV 的 Task／Share／A34／A35 全部为 0，不留半截行。
    ///
    /// 开门：<c>APS_A34ROLLBACK=1 APS_A34ROLLBACK_PV=999677 APS_A34ROLLBACK_RUN=999539</c>。
    /// ⚠ 与样本跑批一样会先删目标 PV 的结果表，故**只点心弃 PV**（默认 999677，是本方早期 PVR 产物）。
    /// </summary>
    [Fact(DisplayName = "2号位: A34/A35 失败回滚（默认跳过）")]
    public async Task RunRollbackAsync()
    {
        Skip.IfNot(string.Equals(Env("APS_A34ROLLBACK"), "1", StringComparison.Ordinal),
            "失败回滚验证默认关闭。设 APS_A34ROLLBACK=1 显式开启。");

        var pv = int.TryParse(Env("APS_A34ROLLBACK_PV"), out var p) && p > 0 ? p : 999677;
        var run = int.TryParse(Env("APS_A34ROLLBACK_RUN"), out var r) && r > 0 ? r : 999539;

        var configuration = new ConfigurationBuilder()
            .SetBasePath(System.IO.Directory.GetCurrentDirectory())
            .AddJsonFile("appsettings.Test.json", optional: false)
            .AddJsonFile("appsettings.Test.Local.json", optional: true)
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddDatabaseServices(configuration);
        services.AddGovernanceRepositories();
        services.AddSchedulingServices();
        services.AddBusinessRuleServices();
        services.AddApplicationServices();
        services.AddLogging(b => b.AddProvider(new ConsoleOutLoggerProvider()));
        services.AddScoped<SchedulingOrchestrator>();

        using var provider = services.BuildServiceProvider();
        var cm = provider.GetRequiredService<DatabaseConnectionManager>();
        var orchestrator = provider.GetRequiredService<SchedulingOrchestrator>();

        var pvBefore = await cm.QueryFirstOrDefaultAsync<int>("SELECT ISNULL(MAX(Id),0) FROM PlanVersion", db: DatabaseId.APS);
        _output.WriteLine($"[0] 回滚实验：base PV={pv}, Run={run}, 当前最大 PV={pvBefore}");

        await cm.ExecuteAsync("UPDATE PlanVersion SET Status='BUILDING', ComputedAt=NULL WHERE Id=@Id",
            new { Id = pv }, db: DatabaseId.APS);

        var fired = false;
        LPS.APS.Application.Services.PeggingOrchestrator.PersistFaultInjection = evt =>
        {
            if (evt == "after-A34-insert")
            {
                fired = true;
                throw new InvalidOperationException("TEST-FAULT-INJECTION: 模拟 A34 插入后失败");
            }
        };

        SchedulingRunResult? result;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(8));
            result = await orchestrator.RunSchedulingAndFinalizeAsync(pv, run, 1970L, cts.Token);
        }
        finally
        {
            LPS.APS.Application.Services.PeggingOrchestrator.PersistFaultInjection = null;
        }

        _output.WriteLine($"[1] IsSuccess={result?.IsSuccess}, Error={result?.ErrorMessage ?? "(null)"}, 注入点已触发={fired}");

        var pvAfter = await cm.QueryFirstOrDefaultAsync<int>("SELECT ISNULL(MAX(Id),0) FROM PlanVersion", db: DatabaseId.APS);
        var target = pvAfter > pvBefore ? pvAfter : pv;   // 若新分配了 PVR，就查它
        _output.WriteLine($"[2] 结束后最大 PV={pvAfter}；核查 PV={target}");

        var rows = (await cm.QueryAsync<CountRow>(
            @"SELECT
                (SELECT COUNT(*) FROM [Task] WHERE PlanVersionId=@P) AS TaskCnt,
                (SELECT COUNT(*) FROM AllocationTaskShare WHERE PlanVersionId=@P) AS ShareCnt,
                (SELECT COUNT(*) FROM APS_DemandStageTimingResult WHERE PlanVersionId=@P) AS A34Cnt,
                (SELECT COUNT(*) FROM APS_DemandScheduleTechnicalIssue WHERE PlanVersionId=@P) AS A35Cnt",
            new { P = target }, db: DatabaseId.APS)).Single();

        _output.WriteLine($"[3] 目标 PV={target}: Task={rows.TaskCnt}, Share={rows.ShareCnt}, A34={rows.A34Cnt}, A35={rows.A35Cnt}");

        Assert.True(fired, "注入点未触发——本实验未生效");
        Assert.True(rows.TaskCnt == 0 && rows.ShareCnt == 0 && rows.A34Cnt == 0 && rows.A35Cnt == 0,
            "事务回滚失败：目标 PV 残留半截行");
    }

    private sealed class CountRow
    {
        public int TaskCnt { get; set; }
        public int ShareCnt { get; set; }
        public int A34Cnt { get; set; }
        public int A35Cnt { get; set; }
    }

    [Fact(DisplayName = "2号位: A34/A35 隔离业务样本跑批（默认跳过）")]
    public async Task RunSampleAsync()
    {
        Skip.IfNot(Enabled, "隔离样本跑批默认关闭（会写 APS_Production）。设 APS_A34SAMPLE=1 显式开启。");

        var configuration = new ConfigurationBuilder()
            .SetBasePath(System.IO.Directory.GetCurrentDirectory())
            .AddJsonFile("appsettings.Test.json", optional: false)
            .AddJsonFile("appsettings.Test.Local.json", optional: true)
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddDatabaseServices(configuration);
        services.AddGovernanceRepositories();
        services.AddSchedulingServices();
        services.AddBusinessRuleServices();
        services.AddApplicationServices();
        services.AddLogging(b => b.AddProvider(new ConsoleOutLoggerProvider()));
        services.AddScoped<SchedulingOrchestrator>();

        using var provider = services.BuildServiceProvider();
        var cm = provider.GetRequiredService<DatabaseConnectionManager>();
        var orchestrator = provider.GetRequiredService<SchedulingOrchestrator>();

        var pvBefore = await cm.QueryFirstOrDefaultAsync<int>(
            "SELECT ISNULL(MAX(Id),0) FROM PlanVersion", db: DatabaseId.APS);
        _output.WriteLine($"[0] 起始 PV={PvId}, Run={RunId}, Strategy={StrategyId}, 当前最大 PV={pvBefore}");

        // 复用既有 PV 时必须打回 BUILDING，否则终态会命中重入守卫（与 RunRealSeamAsync 同口径）
        await cm.ExecuteAsync(
            "UPDATE PlanVersion SET Status = 'BUILDING', ComputedAt = NULL WHERE Id = @Id",
            new { Id = PvId }, db: DatabaseId.APS);

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(
            double.TryParse(Env("APS_A34SAMPLE_TIMEOUT_MIN"), out var m) && m > 0 ? m : 8));

        var result = await orchestrator.RunSchedulingAndFinalizeAsync(PvId, RunId, StrategyId, cts.Token);
        _output.WriteLine($"[1] IsSuccess={result.IsSuccess}, Error={result.ErrorMessage ?? "(null)"}, "
            + $"Scheduled={result.ScheduledCount}, Unscheduled={result.UnscheduledCount}");

        // ── 证据：按最近 PlanVersionId 看两张表是否真有行 ──────────────────
        var pvAfter = await cm.QueryFirstOrDefaultAsync<int>(
            "SELECT ISNULL(MAX(Id),0) FROM PlanVersion", db: DatabaseId.APS);
        _output.WriteLine($"[2] 结束后最大 PV={pvAfter}");

        var a34 = (await cm.QueryAsync<PvRow>(
            @"SELECT TOP 5 PlanVersionId, COUNT(*) AS Cnt FROM APS_DemandStageTimingResult
              GROUP BY PlanVersionId ORDER BY PlanVersionId DESC", db: DatabaseId.APS)).ToList();
        var a35 = (await cm.QueryAsync<PvRow>(
            @"SELECT TOP 5 PlanVersionId, COUNT(*) AS Cnt FROM APS_DemandScheduleTechnicalIssue
              GROUP BY PlanVersionId ORDER BY PlanVersionId DESC", db: DatabaseId.APS)).ToList();

        _output.WriteLine("[3] A34 各 PV 行数：" + (a34.Count == 0 ? "（无任何行）"
            : string.Join("; ", a34.Select(x => $"{x.PlanVersionId}={x.Cnt}"))));
        _output.WriteLine("[3] A35 各 PV 行数：" + (a35.Count == 0 ? "（无任何行）"
            : string.Join("; ", a35.Select(x => $"{x.PlanVersionId}={x.Cnt}"))));

        Assert.True(result.IsSuccess, $"主链未成功：{result.ErrorMessage}");
        Assert.True(a34.Count > 0, "A34 无任何落库行 —— 写入路径未生效");
    }

    private sealed class PvRow
    {
        public int PlanVersionId { get; set; }
        public int Cnt { get; set; }
    }
}
