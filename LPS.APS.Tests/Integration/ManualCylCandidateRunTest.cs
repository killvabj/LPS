using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LPS.APS.Application.Extensions;
using LPS.APS.Application.Services;
using LPS.APS.BusinessRules.Extensions;
using LPS.APS.Core.Dto;
using LPS.APS.Core.DTOs.Governance;
using LPS.APS.Core.Interfaces;
using LPS.APS.Engine.Data;
using LPS.APS.Engine.Extensions;
using LPS.APS.Scheduling.Extensions;
using LPS.APS.Scheduling.Solvers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using Xunit.Abstractions;

namespace LPS.APS.Tests.Integration;

/// <summary>
/// **单域新建 Candidate Run+PV 后跑全链（Pegging → 求解 → 入库）**（2026-12-04，受控入口）。
///
/// <para>用途：0号位/2号位 要求「跑个新号（如 999693）」时，按生产生命周期
/// （<see cref="IRunLifecycleService.CreateCandidateRunAsync"/>）新建一个 <c>MANUAL_RESCHEDULE</c>
/// Run 与其 CANDIDATE 壳，再走 <see cref="SchedulingOrchestrator.RunSchedulingAndFinalizeAsync"/>
/// 完成 Pegging/求解/落库。**结果不回滚**。</para>
///
/// <para>默认关闭：必须 <c>APS_CYL_CANDIDATE_RUN=1</c>。
/// 只建不跑：<c>APS_CYL_CREATE_ONLY=1</c>。目标域：<c>APS_CYL_DOMAIN_KEY</c>（默认 FAMILY_CYL）。</para>
///
/// <para>前置（不满足会 fail-closed 抛错，不留下半成品）：
/// 该 Domain 有 <c>Status=ACTIVE</c> 的计划版本（Base）、MANUAL_RESCHEDULE 有唯一默认策略包版本。</para>
/// </summary>
public sealed class ManualCylCandidateRunTest
{
    private const string GateEnvVar = "APS_CYL_CANDIDATE_RUN";
    private readonly ITestOutputHelper _output;

    public ManualCylCandidateRunTest(ITestOutputHelper output) => _output = output;

    [SkippableFact(DisplayName = "1号位: 新建单域 Candidate Run+PV 并跑 Pegging/求解/入库（生产口径，结果不回滚）")]
    public async Task CreateAndRunAsync()
    {
        Skip.IfNot(Environment.GetEnvironmentVariable(GateEnvVar) == "1",
            $"本入口会**新建 Run/PV 并写 APS_Production**；设 {GateEnvVar}=1 显式开启。");

        var domainKey = Environment.GetEnvironmentVariable("APS_CYL_DOMAIN_KEY") is { Length: > 0 } d
            ? d
            : "FAMILY_CYL";

        var logPath = Environment.GetEnvironmentVariable("APS_SOLVER_LOG_FILE")
                      ?? @"D:\tmp\cyl_candidate_run.log";
        var logDir = Path.GetDirectoryName(logPath);
        if (!string.IsNullOrEmpty(logDir)) Directory.CreateDirectory(logDir);

        await using var logFile = new StreamWriter(
            new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite),
            new UTF8Encoding(false)) { AutoFlush = true };
        var log = TextWriter.Synchronized(logFile);

        using var provider = BuildProvider();
        log.WriteLine($"[diag] provider built {DateTime.Now:HH:mm:ss}");
        var connectionManager = provider.GetRequiredService<DatabaseConnectionManager>();
        var lifecycle = provider.GetRequiredService<IRunLifecycleService>();
        var orchestrator = provider.GetRequiredService<SchedulingOrchestrator>();
        log.WriteLine($"[diag] services resolved {DateTime.Now:HH:mm:ss}");

        log.WriteLine($"==== CYL RUN START {DateTime.Now:yyyy-MM-dd HH:mm:ss} domain={domainKey} ====");

        // 步骤 1：按生产生命周期创建 Run + CANDIDATE 壳（PV）。
        // 历史数据重放：`APS_CYL_DATA_CUTOFF`（如 2026-11-28T10:00:00）显式把本轮事实切面拉回
        // 与库存快照同代的时点，**不修改 APS_ETL_Log 的采集时间**（不改库）。
        DateTime? dataCutoff = null;
        if (DateTime.TryParse(Environment.GetEnvironmentVariable("APS_CYL_DATA_CUTOFF"), out var cutoffParsed))
        {
            dataCutoff = cutoffParsed;
        }

        log.WriteLine($"[0] DataCutoffTime={(dataCutoff?.ToString("yyyy-MM-dd HH:mm:ss") ?? "(now)")}");

        // ⚠ 生产生命周期里 `CreateCandidateRunAsync` **内部同步跑到收口**
        //   （RunLifecycleService 步骤 10：建壳后直接 await RunSchedulingAndFinalizeAsync）
        //   ⇒ 本入口只调一次，不再额外调 orchestrator（否则同一 Run 会跑第二遍）。
        using var cts = new CancellationTokenSource();
        var sw = Stopwatch.StartNew();
        var progress = Task.Run(() => ProgressLoop(log, cts.Token, sw));
        CandidateRunCreatedResult created;
        try
        {
            created = await lifecycle.CreateCandidateRunAsync(new CandidateRunCreateSpec
            {
                RunType = "MANUAL_RESCHEDULE",
                Purpose = "MANUAL_ADJUSTMENT",
                DomainKey = domainKey,
                // `TriggeredBy` 必须是 APS_Auth.[User].LoginName（DepartmentScopeGuard 会据此解析用户）；
                // 默认用系统管理员 admin（Id=1），可用 APS_CYL_ACTOR 覆盖。
                Actor = Environment.GetEnvironmentVariable("APS_CYL_ACTOR") is { Length: > 0 } a ? a : "admin",
                DataCutoffTime = dataCutoff
            }, 1, CancellationToken.None);
        }
        finally
        {
            sw.Stop();
            cts.Cancel();
            try { await progress; } catch { /* 观测线程不抛 */ }
        }

        log.WriteLine($"[0] 新建 ScheduleRunId={created.NewScheduleRunId}, PlanVersionId={created.NewPlanVersionId}, domain={domainKey}");
        log.WriteLine($"[2] 全链耗时 {sw.Elapsed.TotalMinutes:F1} 分钟");

        var runStatus = await connectionManager.QueryFirstOrDefaultAsync<string>(
            "SELECT Status FROM ScheduleRun WHERE Id = @Id", new { Id = created.NewScheduleRunId }, db: DatabaseId.APS);
        var pvStatus = await connectionManager.QueryFirstOrDefaultAsync<string>(
            "SELECT Status FROM PlanVersion WHERE Id = @Id", new { Id = created.NewPlanVersionId }, db: DatabaseId.APS);
        var taskCount = await connectionManager.QueryFirstOrDefaultAsync<int>(
            "SELECT COUNT(*) FROM [Task] WHERE PlanVersionId = @Id", new { Id = created.NewPlanVersionId }, db: DatabaseId.APS);
        log.WriteLine($"[3] ScheduleRun.Status={runStatus}, PlanVersion.Status={pvStatus}, FinalTask={taskCount}");
        log.WriteLine($"==== CYL RUN END {DateTime.Now:yyyy-MM-dd HH:mm:ss} ====");

        _output.WriteLine($"[3] Run={created.NewScheduleRunId}/{runStatus}, PV={created.NewPlanVersionId}/{pvStatus}, FinalTask={taskCount}");
    }

    private static async Task ProgressLoop(TextWriter log, CancellationToken ct, Stopwatch sw)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var s = SolverDiagnostics.LiveSnapshot;
                var body = s is null
                    ? "phase=(装载/Pegging，未开始求解)"
                    : $"phase={s.CurrentPhase}"
                      + $" p2={s.Phase2DemandsProcessed}/{s.Phase2DemandsTotal}"
                      + (s.Phase2DemandsTotal > 0 ? $"({100d * s.Phase2DemandsProcessed / s.Phase2DemandsTotal:F1}%)" : "(?)")
                      + $" p4={s.Phase4UnitsProcessed}/{s.Phase4UnitsTotal}"
                      + $" trials={s.BatchPlanCandidateTrials} slotSearch={s.SlotSearches}";
                log.WriteLine($"[{DateTime.Now:HH:mm:ss}] [PROGRESS] +{sw.Elapsed.TotalMinutes:F1}min {body}"
                              + $" heap={GC.GetTotalMemory(false) / 1024d / 1024d:F0}MB");
            }
            catch (Exception ex)
            {
                try { log.WriteLine($"[PROGRESS] 采样异常（已吞）{ex.GetType().Name}: {ex.Message}"); } catch { }
            }

            try { await Task.Delay(TimeSpan.FromSeconds(5), ct); } catch (OperationCanceledException) { return; }
        }
    }

    private static ServiceProvider BuildProvider()
    {
        var configuration = new ConfigurationBuilder()
            .SetBasePath(Directory.GetCurrentDirectory())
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
        // 复用 ContinuityRedLine 的极简 Console 提供程序（本工程未引 Logging.Console）；
        // 这样 Pegging 各阶段的 ILogger 记录能实时进 stdout。
        services.AddLogging(b => b.AddProvider(new ConsoleOutLoggerProvider()));
        services.AddScoped<SchedulingOrchestrator>();
        return services.BuildServiceProvider();
    }
}
