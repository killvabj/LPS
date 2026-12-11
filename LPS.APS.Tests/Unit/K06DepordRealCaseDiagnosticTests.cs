using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;
using Xunit.Abstractions;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **真实域 DEPORD 越序定点诊断**（PV999597 整域）。
///
/// <para>现象：下游 <c>999597_32122 / BJ_ASSY / M204</c> 计划开始 <b>13:52:11</b>，
/// 而上游 <c>999597_32215 / TJ_MACH / J102</c> 完于 <b>13:59:20</b> —— 下游早开工 7 分钟。</para>
///
/// <para>本用例只做诊断与取证：打印两个需求在 P2 / P4 的 Task 时间、两者之间的链接、
/// 跨物料边是否登记、任务是否被判不可移动，最后跑 P5 打印判负原文。</para>
///
/// <para>入口：`APS_G7_REAL_SLICE`；未设跳过。</para>
/// </summary>
public sealed class K06DepordRealCaseDiagnosticTests
{
    private const string EnvSlice = "APS_G7_REAL_SLICE";

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    private readonly ITestOutputHelper _output;

    public K06DepordRealCaseDiagnosticTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void 真实越序案_999597_32122与32215_定位()
    {
        var path = Environment.GetEnvironmentVariable(EnvSlice);
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            _output.WriteLine($"未设置 {EnvSlice}，跳过。");
            return;
        }

        var request = JsonSerializer.Deserialize<DomainSolveRequest>(File.ReadAllBytes(path!), Options)!;

        // 1) 链接事实
        foreach (var l in request.MaterialRequirementLinks
                     .Where(l => l.ConsumerLogicalDemandKey == "999597_32122"
                                 || l.ConsumerLogicalDemandKey == "999597_32215"))
        {
            _output.WriteLine($"[LINK] {l.ConsumerLogicalDemandKey} <- {l.ProducerLogicalDemandKey} "
                              + $"child={l.ChildDemandKey} req={l.RequiredQty} lag={l.LagMinutes}");
        }

        var constraints = new PhaseOneConstraintBuilder().BuildConstraints(request);
        _output.WriteLine($"[EDGE] CrossMaterialEdges={constraints.CrossMaterialEdges.Count} "
                          + $"ParentToChildren={constraints.CrossMaterialParentToChildren.Count}");
        if (constraints.CrossMaterialParentToChildren.TryGetValue("999597_32122", out var kids))
        {
            _output.WriteLine($"[EDGE] 32122 的子件: {string.Join(",", kids)}");
        }

        // 2) P2 结果
        var initial = new PhaseTwoInitialScheduler().Schedule(request, constraints, CancellationToken.None);
        DumpTimes("P2", initial.ScheduledTasks);

        // 3) P4 结果
        var diagnostics = new PhaseThreeDiagnostics().Diagnose(request, initial, constraints);
        var repair = new PhaseFourLocalRepair().Repair(request, initial, diagnostics, constraints, CancellationToken.None);
        DumpTimes("P4", repair.RepairedTasks);

        // 4) 跨物料校正在 P5 里做了什么
        var p5 = new PhaseFiveCompression().Compress(request, initial, repair, diagnostics, constraints);
        _output.WriteLine($"[P5] Success={p5.Success}");
        foreach (var n in (p5.SolveTraceNotes ?? Array.Empty<SolveTraceNote>())
                     .Where(n => n.ReasonCode.StartsWith("P5_CROSS", StringComparison.Ordinal)
                                 || n.ReasonCode == "PHASE5_BREACH_SCOPE")
                     .Take(5))
        {
            _output.WriteLine($"[P5] {n.ReasonCode}: {n.Message}");
        }
        foreach (var kv in PhaseFiveCompression.SnapshotCrossRepairBreakdown())
        {
            _output.WriteLine($"[SUB] {kv.Key}={kv.Value:F0}ms");
        }

        foreach (var kv in Phase5ValidateProfiler.Snapshot().OrderByDescending(x => x.Value))
        {
            _output.WriteLine($"[VAL] {kv.Key}: {kv.Value:F0} ms");
        }
        _output.WriteLine("[P5] ReplanRefusal=" + (PhaseFiveCompression.LastReplanRefusal ?? "<无>"));
        _output.WriteLine("[P5] ErrorMessage=" + (p5.ErrorMessage ?? "<空>").Split('\n')[0]);
    }

    private void DumpTimes(string tag, IReadOnlyList<FinalTaskDraft> tasks)
    {
        foreach (var key in new[] { "999597_32122", "999597_32215" })
        {
            var ts = tasks.Where(t => t.SourceDraftId == key).OrderBy(t => t.PlannedStartTime).ToList();
            foreach (var t in ts)
            {
                _output.WriteLine($"[{tag}] {key} {t.StageCode}/{t.OperationCode} q={t.Quantity} "
                                  + $"[{t.PlannedStartTime:HH:mm:ss} → {t.PlannedEndTime:HH:mm:ss}] res={t.ResourceId}");
            }
            if (ts.Count == 0) _output.WriteLine($"[{tag}] {key} 无 Task");
        }
    }
}
