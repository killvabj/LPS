using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LPS.APS.Application.Extensions;
using LPS.APS.Application.Services;
using LPS.APS.BusinessRules.Extensions;
using LPS.APS.Engine.Data;
using LPS.APS.Engine.Extensions;
using LPS.APS.Scheduling.Extensions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using FluentAssertions;
using Xunit;
using Xunit.Abstractions;

namespace LPS.APS.Tests.Integration;

/// <summary>
/// **E-02 Run 级同一切面探针**（0号位 2026-11-29 §八）：只读调用
/// <see cref="SchedulingOrchestrator.LoadRunSharedFactsAsync"/> 两次，
/// 比对「日历两级＋资源资格」的行集哈希，证明同一 Run 两次装载得到同一份事实。
///
/// <para>不写库、不建 PV、不跑 Solver。开门：<c>APS_E02_PROBE=1</c>，Run 默认 999539。</para>
/// </summary>
public class E02RunSharedFactsProbeTest
{
    private static string? Env(string n) => Environment.GetEnvironmentVariable(n);
    private static bool Enabled => string.Equals(Env("APS_E02_PROBE"), "1", StringComparison.Ordinal);
    private static int RunId => int.TryParse(Env("APS_E02_RUN"), out var v) && v > 0 ? v : 999539;

    private readonly ITestOutputHelper _output;
    public E02RunSharedFactsProbeTest(ITestOutputHelper output) => _output = output;

    [Fact(DisplayName = "2号位: E-02 Run 级同一切面探针（默认跳过）")]
    public async Task RunProbeAsync()
    {
        Skip.IfNot(Enabled, "E-02 探针默认关闭（读生产库）。设 APS_E02_PROBE=1 开启。");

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
        var orchestrator = provider.GetRequiredService<SchedulingOrchestrator>();

        var f1 = await orchestrator.LoadRunSharedFactsAsync(RunId, CancellationToken.None);
        var f2 = await orchestrator.LoadRunSharedFactsAsync(RunId, CancellationToken.None);

        var hash1 = Hash(f1.Eligibility.Select(e =>
            $"{e.MaterialId}|{e.ProductionDepartmentId}|{e.RouteCode}|{e.PathId}|{e.OperationCode}|{e.ResourceId}"));
        var hash2 = Hash(f2.Eligibility.Select(e =>
            $"{e.MaterialId}|{e.ProductionDepartmentId}|{e.RouteCode}|{e.PathId}|{e.OperationCode}|{e.ResourceId}"));

        _output.WriteLine($"[E-02] Run={RunId}｜批号={f1.BatchId}/{f2.BatchId}｜" +
                          $"上级日历={f1.UpperCalendar.Count}/{f2.UpperCalendar.Count}｜" +
                          $"资源={f1.Resources.Count}/{f2.Resources.Count}｜" +
                          $"设备日历={f1.ResourceCalendarRows.Count}/{f2.ResourceCalendarRows.Count}｜" +
                          $"人工槽日历={f1.ManualSlotCalendarRows.Count}/{f2.ManualSlotCalendarRows.Count}｜" +
                          $"资格行={f1.Eligibility.Count}/{f2.Eligibility.Count}｜范围物料={f1.EligibilityScope.Count}/{f2.EligibilityScope.Count}");
        _output.WriteLine($"[E-02] 资格行集 SHA256 第1次={hash1}");
        _output.WriteLine($"[E-02] 资格行集 SHA256 第2次={hash2}");

        f1.UpperCalendar.Count.Should().Be(f2.UpperCalendar.Count);
        f1.Resources.Count.Should().Be(f2.Resources.Count);
        f1.ResourceCalendarRows.Count.Should().Be(f2.ResourceCalendarRows.Count);
        f1.ManualSlotCalendarRows.Count.Should().Be(f2.ManualSlotCalendarRows.Count);
        f1.Eligibility.Count.Should().Be(f2.Eligibility.Count);
        hash1.Should().Be(hash2, "同一 Run 两次装载必须是同一份事实（同一切面）");
        f1.EligibilityScope.Count.Should().Be(f2.EligibilityScope.Count);
    }

    private static string Hash(System.Collections.Generic.IEnumerable<string> keys)
    {
        var joined = string.Join("\n", keys.OrderBy(k => k, StringComparer.Ordinal));
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(Encoding.UTF8.GetBytes(joined)));
    }
}
