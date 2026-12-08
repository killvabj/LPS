using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LPS.APS.Application.Extensions;
using LPS.APS.Application.Services;
using LPS.APS.BusinessRules.Extensions;
using LPS.APS.Core.Dto;
using LPS.APS.Core.Enum;
using LPS.APS.Core.Interfaces;
using LPS.APS.Core.Models.Scheduling;
using LPS.APS.Engine.Data;
using LPS.APS.Engine.Extensions;
using LPS.APS.Scheduling.Extensions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace LPS.APS.Tests.Integration;

/// <summary>
/// **A34 `BindingRefs` 边级元数据填充率探针**（只读装载；不调 Solver、不写业务表）。
///
/// <para>目的：核查 2026-12-04 PM 联合裁决 §55.4/§55.5 的实现是否真能取到
/// 「边级父 LPD（`ConsumerLogicalDemandKey`）」与「真实父边必要量（`Qty`）」。
/// 该项**曾在 r14755 静默失效**（物料码取自恒空的 `voucher.BomPath`，r14790 已修），
/// 故必须有真实数据面的填充率证据，不能只靠纯函数单测。</para>
///
/// <para><b>只读性</b>：走 `PeggingOrchestrator.RunPeggingOnlyAsync`（到 solveRequest 为止返回）；
/// `persistPositionSnapshot:false`、`writeAuditLog:false`；不调 Solver、不写任何业务结果表、
/// 不建 `ScheduleRun`、不落 `PeggingSupplyAllocation`/`Task`/A34。</para>
///
/// <para><b>开关</b>（默认不跑）：<c>APS_BEM_PROBE=1</c>；
/// <c>APS_BEM_PV</c>（默认 999692）、<c>APS_BEM_STRATEGY</c>（默认 1970）、
/// <c>APS_BEM_ORDERS</c>（必填，逗号分隔订单 Id；建议 3～5 张代表性订单）、
/// <c>APS_BEM_CUTOFF</c>（默认 2026-11-27 13:53:48）、
/// <c>APS_BEM_TIMEOUT_MIN</c>（默认 30）、<c>APS_BEM_OUT</c>（默认 <c>D:/CODE/LPS/_tmp_/binding_edge_meta_fill.txt</c>）。</para>
/// </summary>
public class BindingEdgeMetaFillProbe
{
    private static bool Enabled =>
        string.Equals(Environment.GetEnvironmentVariable("APS_BEM_PROBE"), "1", StringComparison.Ordinal);

    private static int PvId =>
        int.TryParse(Environment.GetEnvironmentVariable("APS_BEM_PV"), out var v) && v > 0 ? v : 999692;

    private static long StrategyId =>
        long.TryParse(Environment.GetEnvironmentVariable("APS_BEM_STRATEGY"), out var v) && v > 0 ? v : 1970L;

    private static DateTime Cutoff =>
        DateTime.TryParse(Environment.GetEnvironmentVariable("APS_BEM_CUTOFF"), out var v)
            ? v : new DateTime(2026, 11, 27, 13, 53, 48);

    private static long[] Orders =>
        (Environment.GetEnvironmentVariable("APS_BEM_ORDERS") ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(long.Parse).ToArray();

    private static int TimeoutMinutes =>
        int.TryParse(Environment.GetEnvironmentVariable("APS_BEM_TIMEOUT_MIN"), out var v) && v > 0 ? v : 30;

    private static string OutPath =>
        Environment.GetEnvironmentVariable("APS_BEM_OUT") is { Length: > 0 } p
            ? p : @"D:/CODE/LPS/_tmp_/binding_edge_meta_fill.txt";

    private sealed class PvRow
    {
        public string? DomainKey { get; set; }
        public DateTime PlanHorizonStart { get; set; }
        public DateTime PlanHorizonEnd { get; set; }
    }

    [Fact(DisplayName = "2号位: BindingRefs 边级元数据填充率（默认跳过；只读装载）")]
    public async Task ProbeFillRate()
    {
        if (!Enabled) return;
        if (Orders.Length == 0) throw new InvalidOperationException("APS_BEM_ORDERS 必填（逗号分隔订单 Id）");

        var logs = new List<string>();
        void Log(string s) { logs.Add(s); Console.WriteLine(s); }

        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder()
            .AddJsonFile("appsettings.Test.json", optional: false)
            .AddJsonFile("appsettings.Test.Local.json", optional: true)
            .Build();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddDatabaseServices(configuration);
        services.AddGovernanceRepositories();
        services.AddSchedulingServices();
        services.AddBusinessRuleServices();
        services.AddApplicationServices();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        services.AddScoped<SchedulingOrchestrator>();

        using var sp = services.BuildServiceProvider();
        var conn = sp.GetRequiredService<DatabaseConnectionManager>();
        var pv = await conn.QueryFirstOrDefaultAsync<PvRow>(
            "SELECT DomainKey, PlanHorizonStart, PlanHorizonEnd FROM PlanVersion WHERE Id=@p",
            new { p = PvId }, db: DatabaseId.APS);
        if (pv is null) { Log($"PV {PvId} 不存在"); return; }

        var sourceRunId = await conn.QueryFirstOrDefaultAsync<int?>(
            "SELECT SourceScheduleRunId FROM PlanVersion WHERE Id=@p",
            new { p = PvId }, db: DatabaseId.APS) ?? 0;

        using var scope = sp.CreateScope();
        var scheduling = scope.ServiceProvider.GetRequiredService<SchedulingOrchestrator>();
        var pegging = (PeggingOrchestrator)scope.ServiceProvider.GetRequiredService<IPeggingOrchestrator>();

        var schedulingContext = new SchedulingContext
        {
            ScheduleRunId = sourceRunId,
            StrategyProfileVersionId = StrategyId,
            DataCutoffTime = Cutoff,
            PlanHorizonStart = pv.PlanHorizonStart,
            PlanHorizonEnd = pv.PlanHorizonEnd
        };
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(TimeoutMinutes));
        await scheduling.LoadResourcesAndCalendarAsync(schedulingContext, cts.Token);

        var request = new PeggingExecutionRequest
        {
            PlanVersionId = PvId,
            DomainKey = pv.DomainKey ?? string.Empty,
            OrderIds = Orders.ToList(),
            SnapshotAt = Cutoff,
            FrozenWindowStart = Cutoff,
            FrozenWindowEnd = Cutoff.AddHours(2),
            AllowCrossFactory = false,
            DefaultStrategy = PeggingStrategyType.FIFO,
            MaxBomDepth = 10,
            TimeoutSeconds = TimeoutMinutes * 60,
            ExecutionMode = "FULL_RUN",
            IsCandidate = false,
            BasePlanVersionId = null,
            SchedulingContext = schedulingContext
        };

        var payload = await pegging.RunPeggingOnlyAsync(
            request, cts.Token, scopeBomToOrders: true,
            persistPositionSnapshot: false, writeAuditLog: false);

        var bindings = payload.SolveRequest.DemandStageChainBindings
            ?? Array.Empty<DemandStageChainBinding>();
        var meta = payload.BindingEdgeMeta;

        var withParent = bindings.Count(b => !string.IsNullOrWhiteSpace(b.ParentMaterialCode));
        var lpdFilled = bindings.Count(b =>
            meta.ConsumerLpdsByBinding.TryGetValue(
                DemandStageTimingProjector.BindingMetaKey(b.LogicalDemandKey, b.BindingKey), out var v)
            && v.Count > 0);
        var lpdExpanded = meta.ConsumerLpdsByBinding.Values.Sum(v => v.Count);
        var qtyFilled = bindings.Count(b =>
            meta.EdgeQtyByBinding.TryGetValue(
                DemandStageTimingProjector.BindingMetaKey(b.LogicalDemandKey, b.BindingKey), out var q)
            && q.HasValue);

        Log($"[BEM] PV={PvId} Domain={pv.DomainKey} Orders={string.Join(",", Orders)} Cutoff={Cutoff:O}");

        // 诊断分组：先看绑定本身长什么样，再判"有父件码为 0"是链没出、还是实例没带父件码。
        var demandList = payload.SolveRequest.LogicalProductionDemands ?? Array.Empty<LogicalProductionDemand>();
        Log($"[BEM] 需求={demandList.Count}（根={demandList.Count(d => d.IsRootDemand)}，非根={demandList.Count(d => !d.IsRootDemand)}）");
        foreach (var g in bindings.GroupBy(b => b.Status ?? "(空)", StringComparer.Ordinal).OrderByDescending(g => g.Count()))
            Log($"[BEM]   绑定状态 {g.Key}: {g.Count()}");
        var scopeCounts = bindings.GroupBy(b => (b.BindingKey ?? "").Split('|')[0], StringComparer.Ordinal)
            .OrderByDescending(g => g.Count());
        Log("[BEM] 绑定按 scope：" + string.Join(" | ", scopeCounts.Select(g => $"{g.Key}={g.Count()}")));
        var nullParent = bindings.Count(b => string.IsNullOrWhiteSpace(b.ParentMaterialCode));
        Log($"[BEM] 绑定 parentCode 为空={nullParent}，非空={bindings.Count - nullParent}");
        foreach (var s in bindings.Take(5)) Log($"[BEM]   绑定样本 {s.BindingKey} parent={s.ParentMaterialCode ?? "(null)"} status={s.Status}");

        var linkList = payload.SolveRequest.MaterialRequirementLinks ?? Array.Empty<MaterialRequirementLink>();
        Log($"[BEM] Links={linkList.Count}（ConsumerLPD非空={linkList.Count(l => !string.IsNullOrEmpty(l.ConsumerLogicalDemandKey))}，" +
            $"ChildDemandKey非空={linkList.Count(l => !string.IsNullOrEmpty(l.ChildDemandKey))}，" +
            $"不同ConsumerLPD={linkList.Select(l => l.ConsumerLogicalDemandKey).Distinct(StringComparer.Ordinal).Count()}）");

        Log($"[BEM] 绑定={bindings.Count} 有父件码={withParent} 父LPD命中绑定={lpdFilled}（展开关联 {lpdExpanded} 条）父边量填入={qtyFilled}");

        // 多父件子件样本：同一 ChildDemandKey 有 ≥2 个不同 Consumer LPD（A-X/B-X 形态）
        var links = payload.SolveRequest.MaterialRequirementLinks ?? Array.Empty<MaterialRequirementLink>();
        var multiParent = links
            .Where(l => !string.IsNullOrEmpty(l.ChildDemandKey) && !string.IsNullOrEmpty(l.ConsumerLogicalDemandKey))
            .GroupBy(l => l.ChildDemandKey, StringComparer.Ordinal)
            .Where(g => g.Select(x => x.ConsumerLogicalDemandKey).Distinct(StringComparer.Ordinal).Count() > 1)
            .ToList();
        Log($"[BEM] 多父件子需求键={multiParent.Count}（A-X/B-X 形态样本）");
        foreach (var g in multiParent.Take(5))
        {
            var parts = g.Select(x => $"{x.ConsumerLogicalDemandKey}→{x.RequiredQty}")
                         .Distinct(StringComparer.Ordinal).Take(4);
            Log($"[BEM]   child={g.Key} : {string.Join(" | ", parts)}");
        }

        // 逐边量 vs 承接量：提示两者不同（防把 RequiredQty 当父边量）
        var reqVsEdge = bindings
            .Where(b => meta.EdgeQtyByBinding.TryGetValue(
                DemandStageTimingProjector.BindingMetaKey(b.LogicalDemandKey, b.BindingKey), out var q) && q.HasValue)
            .Take(10)
            .Select(b => $"{b.BindingKey}:Qty={meta.EdgeQtyByBinding[DemandStageTimingProjector.BindingMetaKey(b.LogicalDemandKey, b.BindingKey)]}")
            .ToList();
        foreach (var s in reqVsEdge) Log($"[BEM] 边量样本 {s}");

        Log($"[BEM] 结论：{(withParent > 0 && lpdFilled == 0 ? "❌ 静默失效（有父件码但父LPD全空）" : qtyFilled == withParent && withParent > 0 ? "✅ 全部填充" : "⚠ 部分填充，见计数")}");

        Directory.CreateDirectory(Path.GetDirectoryName(OutPath)!);
        File.WriteAllLines(OutPath, logs);
    }
}
