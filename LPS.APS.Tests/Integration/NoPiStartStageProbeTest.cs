using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using LPS.APS.Application.Extensions;
using LPS.APS.Application.Services;
using LPS.APS.Application.Services.Dto;
using LPS.APS.BusinessRules.Extensions;
using LPS.APS.Core.Dto;
using LPS.APS.Core.Models.Scheduling;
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
/// **无 PI 需求起点为空（75 条）定向核证探针**（0号位 2026-11-29 §6）。
///
/// 只跑 Pegging（不调 Solver、不写库、**不落整份 JSON**），直接统计：
///   · 无 PI 需求数、其中 `StartStageCode` 为空的数量；
///   · 空起点的逐条绑定状态（无绑定／非 RESOLVED／RESOLVED 但 ChainRefId 空）；
///   · 输出小 TSV 供逐条核。
///
/// 开门：<c>APS_NOPI_PROBE=1 APS_NOPI_PROBE_PV=999634</c>，默认跳过。
/// </summary>
public class NoPiStartStageProbeTest
{
    private static string? Env(string n) => Environment.GetEnvironmentVariable(n);
    private static bool Enabled => string.Equals(Env("APS_NOPI_PROBE"), "1", StringComparison.Ordinal);
    private static int PvId => int.TryParse(Env("APS_NOPI_PROBE_PV"), out var v) && v > 0 ? v : 999634;
    private static string OutDir => Env("APS_NOPI_PROBE_OUT") is { Length: > 0 } d ? d : @"D:/tmp/nopi";

    private readonly ITestOutputHelper _output;
    public NoPiStartStageProbeTest(ITestOutputHelper output) => _output = output;

    [Fact(DisplayName = "2号位: 无PI需求起点为空定向核证（默认跳过）")]
    public async Task RunProbeAsync()
    {
        Skip.IfNot(Enabled, "探针默认关闭。设 APS_NOPI_PROBE=1 开启。");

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
        services.AddScoped<PeggingOrchestrator>();

        using var provider = services.BuildServiceProvider();
        var cm = provider.GetRequiredService<DatabaseConnectionManager>();
        var scheduling = provider.GetRequiredService<SchedulingOrchestrator>();
        var pegging = provider.GetRequiredService<PeggingOrchestrator>();

        var pv = (await cm.QueryAsync<PvRow>(
            @"SELECT TOP 1 Id, VersionCode, DomainKey, PlanHorizonStart, PlanHorizonEnd, SourceScheduleRunId
              FROM PlanVersion WHERE Id=@Id", new { Id = PvId }, db: DatabaseId.APS)).Single();

        var strategy = await cm.QueryFirstOrDefaultAsync<long?>(
            "SELECT StrategyProfileVersionId FROM ScheduleRun WHERE Id=@Id",
            new { Id = pv.SourceScheduleRunId }, db: DatabaseId.APS)
            ?? throw new InvalidOperationException("Run 无策略版本");

        // 复用生产装载（反射，含 E-02 新增的可选参数）
        var pi = typeof(PlanVersionInfoDto);
        var pvInfo = new PlanVersionInfoDto
        {
            Id = pv.Id, VersionCode = pv.VersionCode, DomainKey = pv.DomainKey,
            PlanHorizonStart = pv.PlanHorizonStart, PlanHorizonEnd = pv.PlanHorizonEnd
        };
        var ctxMi = scheduling.GetType().GetMethod("LoadSchedulingContextAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var ctxTask = (Task)ctxMi.Invoke(scheduling, new object?[] { pvInfo, pv.SourceScheduleRunId, CancellationToken.None, null })!;
        await ctxTask;
        var context = (SchedulingContext)ctxTask.GetType().GetProperty("Result")!.GetValue(ctxTask)!;
        context.StrategyProfileVersionId = strategy;
        // 截止时点必须用本 Run 冻结值（手写入口为 null 会回退 Now ⇒ 快照超 24h 被拒）
        var runCutoff = await cm.QueryFirstOrDefaultAsync<DateTime?>(
            "SELECT DataCutoffTime FROM ScheduleRun WHERE Id=@Id",
            new { Id = pv.SourceScheduleRunId }, db: DatabaseId.APS);
        context.DataCutoffTime = runCutoff;

        await InvokeVoid(scheduling, "LoadStrategyConfigAsync", context, strategy, CancellationToken.None);
        await InvokeVoid(scheduling, "LoadPipelineSupplyAsync", context, CancellationToken.None);

        // 200 单定向下探（与 11-27 的 75 条同口径）：OrderId >= 12912678 取前 200
        var orderIds = (await cm.QueryAsync<long>(
            @"SELECT TOP (200) Id FROM [Order] WHERE PlanVersionId=@P AND Id>=12912678 ORDER BY Id",
            new { P = pv.Id }, db: DatabaseId.APS)).ToList();

        var request = new PeggingExecutionRequest
        {
            PlanVersionId = pv.Id,
            DomainKey = pv.DomainKey ?? string.Empty,
            OrderIds = orderIds,
            MaxBomDepth = 10,
            TimeoutSeconds = 300,
            ExecutionMode = "FULL_RUN",
            IsCandidate = false,
            BasePlanVersionId = null,
            ExternalDomainResourceBlocks = null,
            SnapshotAt = runCutoff ?? default,
            SchedulingContext = context
        };

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(
            double.TryParse(Env("APS_NOPI_PROBE_TIMEOUT_MIN"), out var tm) && tm > 0 ? tm : 25));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var payload = await pegging.RunPeggingOnlyAsync(request, cts.Token, scopeBomToOrders: true, persistPositionSnapshot: false);
        sw.Stop();
        _output.WriteLine($"[NoPI] Pegging 完成 {sw.Elapsed.TotalSeconds:F1}s；LPD={payload.SolveRequest.LogicalProductionDemands.Count}");

        var demands = payload.SolveRequest.LogicalProductionDemands;
        var bindings = payload.SolveRequest.DemandStageChainBindings ?? Array.Empty<DemandStageChainBinding>();
        var bindingByDemand = bindings
            .Where(b => !string.IsNullOrEmpty(b.LogicalDemandKey))
            .GroupBy(b => b.LogicalDemandKey!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var noPi = demands.Where(d => string.IsNullOrWhiteSpace(d.ProductionInstructionNo)).ToList();
        var empty = noPi.Where(d => string.IsNullOrWhiteSpace(d.StartStageCode)).ToList();

        int NoBind(DemandStageChainBinding? b) => b is null ? 1 : 0;
        var cls = empty.GroupBy(d =>
        {
            bindingByDemand.TryGetValue(d.LogicalDemandKey, out var b);
            if (b is null) return "NO_BINDING";
            if (!string.Equals(b.Status, StageChainBindingStatus.Resolved, StringComparison.Ordinal)) return "BIND_" + b.Status;
            return string.IsNullOrEmpty(b.ChainRefId) ? "RESOLVED_BUT_NO_CHAINREF" : "RESOLVED_WITH_CHAINREF";
        }).ToDictionary(g => g.Key, g => g.Count());

        _output.WriteLine($"[NoPI] 无PI需求={noPi.Count}；其中起点为空={empty.Count}");
        foreach (var kv in cls.OrderByDescending(k => k.Value))
            _output.WriteLine($"[NoPI]   {kv.Key} = {kv.Value}");

        Directory.CreateDirectory(OutDir);
        var tsv = Path.Combine(OutDir, $"nopi_startstage_{pv.Id}.tsv");
        using (var w = new StreamWriter(tsv))
        {
            w.WriteLine("LogicalDemandKey\tMaterialId\tOrderId\tNetOutputQty\tBindingStatus\tChainRefId\tStageScopeType\tResolvedBOMNO\tRepWorksetId");
            foreach (var d in empty)
            {
                bindingByDemand.TryGetValue(d.LogicalDemandKey, out var b);
                w.WriteLine($"{d.LogicalDemandKey}\t{d.MaterialId}\t{d.OrderId}\t{d.NetOutputQty}\t{b?.Status}\t{b?.ChainRefId}\t{b?.StageScopeType}\t{b?.ResolvedBOMNO}\t{b?.RepWorksetId}");
            }
        }
        _output.WriteLine($"[NoPI] 明细 TSV：{tsv}");

        // 结论断言只用于门禁：空集合也要能跑完
        Assert.NotNull(payload.SolveRequest);
    }

    private static async Task InvokeVoid(object target, string method, params object?[] args)
    {
        var mi = target.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"找不到私有方法 {method}");
        await (Task)mi.Invoke(target, args)!;
    }

    private sealed class PvRow
    {
        public int Id { get; set; }
        public string? VersionCode { get; set; }
        public string? DomainKey { get; set; }
        public DateTime PlanHorizonStart { get; set; }
        public DateTime PlanHorizonEnd { get; set; }
        public int SourceScheduleRunId { get; set; }
    }
}
