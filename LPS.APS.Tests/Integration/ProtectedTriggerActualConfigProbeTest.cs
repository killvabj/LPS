using System;
using System.Threading;
using System.Threading.Tasks;
using LPS.APS.Application.Extensions;
using LPS.APS.Application.Services;
using LPS.APS.BusinessRules.Extensions;
using LPS.APS.Core.Interfaces;
using LPS.APS.Engine.Extensions;
using LPS.APS.Scheduling.Extensions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using Xunit.Abstractions;

namespace LPS.APS.Tests.Integration;

/// <summary>
/// **需求保护触发：用生产实际生效配置验证 OR 组合与 SALES_ORDER 强制闸**（0号位 2026-11-30 §4）。
///
/// <para>读取真实策略包快照的 `$.Lock.Trigger`（默认 SPV=1970 即 SP-PROD-V1.0 → PS2365），
/// 用合成事实逐项验证：24h / ERP 延期 / 两种成熟度 / VIP 各自命中；非 SALES_ORDER 全命中也不保护。</para>
///
/// <para>只读、不写库；默认跳过，开门：<c>APS_PROTECTED_CFG_PROBE=1</c>；SPV 可用
/// <c>APS_PROTECTED_CFG_SPV</c> 覆盖。</para>
/// </summary>
public class ProtectedTriggerActualConfigProbeTest
{
    private static string? Env(string n) => Environment.GetEnvironmentVariable(n);
    private static bool Enabled => string.Equals(Env("APS_PROTECTED_CFG_PROBE"), "1", StringComparison.Ordinal);
    private static long SpvId => long.TryParse(Env("APS_PROTECTED_CFG_SPV"), out var v) && v > 0 ? v : 1970;

    private static readonly DateTime Basis = new(2026, 11, 30, 9, 0, 0, DateTimeKind.Unspecified);

    private readonly ITestOutputHelper _output;
    public ProtectedTriggerActualConfigProbeTest(ITestOutputHelper output) => _output = output;

    private static DemandProtectionTriggerEvaluator.DemandFacts Facts(
        DateTime? due, string? delay = "ON_TIME", string? tier = "GENERAL",
        string? orderType = "SALES_ORDER", string? maturity = null)
        => new(due, delay, tier, orderType, maturity);

    [Fact(DisplayName = "2号位: 需求保护触发按生产实际配置验证（默认跳过）")]
    public async Task VerifyActualConfigTriggersAsync()
    {
        Skip.IfNot(Enabled, "需求保护配置探针默认关闭（读生产库）。设 APS_PROTECTED_CFG_PROBE=1 开启。");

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

        using var provider = services.BuildServiceProvider();
        var snapshotProvider = provider.GetRequiredService<IFrozenStrategySnapshotProvider>();

        var snapshot = await snapshotProvider.GetFrozenStrategySnapshotAsync(SpvId, CancellationToken.None);
        var block = snapshot.Lock;
        var trigger = block.Trigger;

        _output.WriteLine($"[CFG] SPV={SpvId}｜PS={snapshot.ParameterSetVersionId}｜" +
                          $"24h={trigger.UseRemainingTimeThreshold}({trigger.RemainingTimeThresholdHours}h)｜" +
                          $"Delayed={trigger.ProtectDelayed}｜VIP={trigger.ProtectVipTier}({trigger.VipTierValue})｜" +
                          $"Types=[{string.Join(",", trigger.ProtectedOrderTypes)}]｜" +
                          $"Maturity={trigger.ProtectMaturityStatus}[{string.Join(",", trigger.MaturityStatusValues)}]｜" +
                          $"DNF={(trigger.TriggerConditionGroups is { Count: > 0 } ? "present" : "null")}");

        Skip.If(trigger.TriggerConditionGroups is { Count: > 0 },
            "实际配置使用 TriggerConditionGroups（DNF）；本探针只覆盖旧布尔簇，DNF 由另一任务覆盖。");

        // T1 24h
        Skip.IfNot(trigger.UseRemainingTimeThreshold, "实际配置未启用 24h 触发");
        var dueIn = Basis.AddHours(Math.Max(0, trigger.RemainingTimeThresholdHours - 1));
        var v1 = DemandProtectionTriggerEvaluator.Evaluate(block, Facts(dueIn), Basis);
        Assert.True(v1.IsProtected);
        Assert.Equal(DemandProtectionTriggerEvaluator.ProtectionTrigger.RemainingTimeThreshold, v1.MatchedTrigger);

        // T2 ERP 延期（交期远，避免被 T1 抢先）
        Skip.IfNot(trigger.ProtectDelayed, "实际配置未启用延期触发");
        var far = Basis.AddDays(60);
        var v2 = DemandProtectionTriggerEvaluator.Evaluate(block, Facts(far, delay: "FIRST_DELAY"), Basis);
        Assert.True(v2.IsProtected);
        Assert.Equal(DemandProtectionTriggerEvaluator.ProtectionTrigger.Delayed, v2.MatchedTrigger);

        // T3 VIP
        Skip.IfNot(trigger.ProtectVipTier && !string.IsNullOrWhiteSpace(trigger.VipTierValue), "实际配置未启用 VIP 触发");
        var v3 = DemandProtectionTriggerEvaluator.Evaluate(block, Facts(far, tier: trigger.VipTierValue), Basis);
        Assert.True(v3.IsProtected);
        // 现行配置 ProtectedOrderTypes=[SALES_ORDER] 会在 T3 之前（T4）抢先命中，故用 WouldMatch 证明 T3 谓词本身成立。
        Assert.True(DemandProtectionTriggerEvaluator.WouldMatch(
            trigger, DemandProtectionTriggerEvaluator.ProtectionTrigger.VipTier,
            Facts(far, tier: trigger.VipTierValue), Basis));

        // T5 成熟度：逐个值验证
        Skip.IfNot(trigger.ProtectMaturityStatus && trigger.MaturityStatusValues is { Count: > 0 },
            "实际配置未启用成熟度触发");
        foreach (var maturity in trigger.MaturityStatusValues)
        {
            var facts5 = Facts(far, maturity: maturity);
            var v5 = DemandProtectionTriggerEvaluator.Evaluate(block, facts5, Basis);
            Assert.True(v5.IsProtected, $"成熟度 {maturity} 应命中");
            // T4（ProtectedOrderTypes 含 SALES_ORDER）会先命中，T5 被覆盖属正常；用 WouldMatch 证明 T5 谓词成立。
            Assert.True(DemandProtectionTriggerEvaluator.WouldMatch(
                trigger, DemandProtectionTriggerEvaluator.ProtectionTrigger.MaturityStatus, facts5, Basis));
        }

        // 非 SALES_ORDER：即使全部触发都命中，也不保护
        var vNo = DemandProtectionTriggerEvaluator.Evaluate(
            block,
            Facts(dueIn, delay: "FIRST_DELAY", tier: trigger.VipTierValue, orderType: "PRODUCTION_INSTRUCTION",
                  maturity: trigger.MaturityStatusValues is { Count: > 0 } ? trigger.MaturityStatusValues[0] : null),
            Basis);
        Assert.False(vNo.IsProtected);
        Assert.Contains("SALES_ORDER", vNo.Gap);

        _output.WriteLine("[CFG] 全部断言通过：24h/延期/VIP/成熟度逐项命中；非 SALES_ORDER 全命中仍不保护。");
    }
}
