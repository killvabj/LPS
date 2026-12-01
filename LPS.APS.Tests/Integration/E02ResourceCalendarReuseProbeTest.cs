using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LPS.APS.Application.Extensions;
using LPS.APS.Application.Services;
using LPS.APS.BusinessRules.Extensions;
using LPS.APS.Core.Models.Scheduling;
using LPS.APS.Engine.Data;
using LPS.APS.Engine.Extensions;
using LPS.APS.Scheduling.Extensions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;
using Xunit.Abstractions;

namespace LPS.APS.Tests.Integration;

/// <summary>
/// **E-02 域内「零查询」探针**（2026-11-30）：先在 Run 入口装载五类事实（SNAPSHOT），
/// 再把事实喂给 `LoadResourcesAndCalendarAsync`，断言**域内不再发生任何 QueryAsync**。
///
/// 只读、不写库、不跑 Solver；默认跳过，开门：<c>APS_E02_PROBE=1</c>。
/// </summary>
public class E02ResourceCalendarReuseProbeTest
{
    private static string? Env(string n) => Environment.GetEnvironmentVariable(n);
    private static bool Enabled => string.Equals(Env("APS_E02_PROBE"), "1", StringComparison.Ordinal);
    private static int RunId => int.TryParse(Env("APS_E02_RUN"), out var v) && v > 0 ? v : 999539;

    private readonly ITestOutputHelper _output;
    public E02ResourceCalendarReuseProbeTest(ITestOutputHelper output) => _output = output;

    /// <summary>计数用连接管理器：只统计域内 QueryAsync 次数。</summary>
    private sealed class CountingConnectionManager : DatabaseConnectionManager
    {
        public int QueryCount;

        public CountingConnectionManager(IOptions<LPS.APS.Engine.Configuration.DatabaseOptions> options)
            : base(options, null) { }

        public override async Task<IEnumerable<T>> QueryAsync<T>(
            string sql, object? parameters = null, CommandType commandType = CommandType.Text,
            DatabaseId db = DatabaseId.APS, int? commandTimeout = null)
        {
            QueryCount++;
            return await base.QueryAsync<T>(sql, parameters, commandType, db, commandTimeout);
        }
    }

    [Fact(DisplayName = "2号位: E-02 域内零查询探针（默认跳过）")]
    public async Task DomainLoad_UsesRunFacts_NoQueryAsync()
    {
        Skip.IfNot(Enabled, "E-02 探针默认关闭（读生产库）。设 APS_E02_PROBE=1 开启。");

        var configuration = new ConfigurationBuilder()
            .SetBasePath(System.IO.Directory.GetCurrentDirectory())
            .AddJsonFile("appsettings.Test.json", optional: false)
            .AddJsonFile("appsettings.Test.Local.json", optional: true)
            .Build();

        var options = new LPS.APS.Engine.Configuration.DatabaseOptions
        {
            APS = new LPS.APS.Engine.Configuration.DatabaseConnectionOptions
            { ConnectionString = configuration["Database:APS:ConnectionString"]! },
            ODS = new LPS.APS.Engine.Configuration.DatabaseConnectionOptions
            { ConnectionString = configuration["Database:ODS:ConnectionString"]! },
            Auth = new LPS.APS.Engine.Configuration.DatabaseConnectionOptions
            { ConnectionString = configuration["Database:Auth:ConnectionString"]! }
        };

        var counting = new CountingConnectionManager(Options.Create(options));

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddDatabaseServices(configuration);
        services.AddSingleton<DatabaseConnectionManager>(counting);   // 覆盖默认注册
        services.AddGovernanceRepositories();
        services.AddSchedulingServices();
        services.AddBusinessRuleServices();
        services.AddApplicationServices();
        services.AddLogging();
        services.AddScoped<SchedulingOrchestrator>();

        using var provider = services.BuildServiceProvider();
        var orchestrator = provider.GetRequiredService<SchedulingOrchestrator>();
        var cm = provider.GetRequiredService<DatabaseConnectionManager>();

        // ① 入口：五类事实一次快照装载（此步允许查询）
        var facts = await orchestrator.LoadRunSharedFactsAsync(RunId, CancellationToken.None);
        _output.WriteLine($"[E-02] 批号={facts.BatchId}｜日历={facts.UpperCalendar.Count}｜资源={facts.Resources.Count}｜" +
                          $"设备日历={facts.ResourceCalendarRows.Count}｜人工槽日历={facts.ManualSlotCalendarRows.Count}｜" +
                          $"资格行={facts.Eligibility.Count}");

        // ② 域内：把事实喂给资源/日历装载，统计查询次数
        counting.QueryCount = 0;
        var context = new SchedulingContext
        {
            DataCutoffTime = DateTime.Now,
            PlanHorizonStart = DateTime.Today,
            PlanHorizonEnd   = DateTime.Today.AddDays(90)
        };
        await orchestrator.LoadResourcesAndCalendarAsync(context, CancellationToken.None, facts);

        _output.WriteLine($"[E-02] 域内 QueryAsync 次数={counting.QueryCount}｜" +
                          $"已装资源={context.Resources.Count}｜上级日历={context.UpperLevelCalendarFacts.Count}");

        // ③ 快照事务结束后，同一管理器再访问**远端同义词**：若 SNAPSHOT 隔离污染了池中连接，
        //    这里会报「SNAPSHOT 不支持远程访问」；复位正确则应正常返回。
        var remoteProbe = (await cm.QueryAsync<string>(
            "SELECT TOP 1 ProcessCode FROM ext_MES_ProcessCode_View", db: DatabaseId.APS)).ToList();
        Assert.NotEmpty(remoteProbe);
        _output.WriteLine($"[E-02] 快照后远端同义词访问正常（{remoteProbe[0]}）");
        counting.QueryCount = 0;   // 远端探针不计入“域内查询”断言

        Assert.Equal(0, counting.QueryCount);
        Assert.Equal(facts.UpperCalendar.Count, context.UpperLevelCalendarFacts.Count);
        Assert.True(context.Resources.Count > 0);
        Assert.True(context.UpperLevelCalendarFactsLoaded);
    }
}
