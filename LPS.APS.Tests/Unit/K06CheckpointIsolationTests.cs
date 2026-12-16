using System;
using System.Collections.Generic;
using System.IO;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **检查点防覆盖隔离（0号位 2026-12-15 执行函 §3 批准）——固定正反例，1号位 自建。**
///
/// <para>起因：Run 999622 十个域共用同一 `APS_SOLVE_CHECKPOINT_DIR`，落盘名固定为
/// `{stage}.state.json`（不含 Run/PV/Domain）⇒ 后一域覆盖前一域，整轮只剩最后一域，
/// G6「关键 P2/P4 现场保全」在多域串行下实际失效。</para>
///
/// <para>本类验证：① 双域串行各自隔离；② 同域第二次另起 attempt 且前件不变；
/// ③ 同一次求解的 P2/P4 落同一 attempt；④ **显式目录 API 行为不变**（测试/探针契约不破）。</para>
///
/// <para>**不设进程级环境变量**：改用 `TryWriteStageIsolatedTo`（与环境变量入口同一份隔离实现，
/// 目录显式传入），避免与并行测试互踩。纯本地临时目录，不连库、不跑 Solver。</para>
/// </summary>
public sealed class K06CheckpointIsolationTests
{
    private static DomainSolveRequest Req(int pv, string domain, long? runId = 999622) => new()
    {
        ScheduleRunId = runId,
        PlanVersionId = pv,
        DomainKey = domain,
        LogicalProductionDemands = new List<LogicalProductionDemand>()
    };

    private static List<FinalTaskDraft> Tasks(int n)
    {
        var list = new List<FinalTaskDraft>(n);
        for (var i = 0; i < n; i++)
        {
            list.Add(new FinalTaskDraft
            {
                FinalDraftId = "FD-" + i.ToString("D6"),
                SourceDraftId = "D" + (i % 3 + 1),
                MaterialId = 100 + i,
                StageCode = "CN_MACH",
                OperationCode = "J101",
                Quantity = 1m + i,
                PlannedStartTime = new DateTime(2026, 12, 10, 8, 0, 0),
                PlannedEndTime = new DateTime(2026, 12, 10, 9, 0, 0)
            });
        }
        return list;
    }

    private static string NewRoot()
    {
        var p = Path.Combine(Path.GetTempPath(), "ckpt_iso_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(p);
        return p;
    }

    private static void Write(string root, string stage, DomainSolveRequest req, int taskCount)
        => Assert.NotNull(SolveCheckpoint.TryWriteStageIsolatedTo(
            root, stage, req, new ConstraintContext(), Tasks(taskCount), Array.Empty<string>()));

    // ── 正例 1：双域串行，各自隔离，前件不被覆盖 ──────────────────────────
    [Fact]
    public void 双域串行_各自隔离_前件不被覆盖()
    {
        var root = NewRoot();
        try
        {
            Write(root, "Phase2", Req(999745, "FAMILY_CYL"), 3);
            var first = Directory.GetFiles(root, "Phase2.state.json", SearchOption.AllDirectories);
            Assert.Single(first);
            var firstBytes = File.ReadAllBytes(first[0]);

            Write(root, "Phase2", Req(999746, "FAMILY_FRL"), 5);   // 第二个域

            var all = Directory.GetFiles(root, "Phase2.state.json", SearchOption.AllDirectories);
            Assert.Equal(2, all.Length);
            Assert.Contains(first[0], all);
            Assert.Equal(firstBytes, File.ReadAllBytes(first[0]));  // 前件逐字节不变

            Assert.Contains("999622_999745_FAMILY_CYL", first[0], StringComparison.Ordinal);
            Assert.Contains(all, p => p.Contains("999622_999746_FAMILY_FRL", StringComparison.Ordinal));
        }
        finally { Directory.Delete(root, true); }
    }

    // ── 正例 2：同域第二次尝试，另起 attempt，前件不变 ────────────────────
    [Fact]
    public void 同域第二次尝试_另起attempt_前件不变()
    {
        var root = NewRoot();
        try
        {
            Write(root, "Phase2", Req(999745, "FAMILY_CYL"), 3);
            var first = Directory.GetFiles(root, "Phase2.state.json", SearchOption.AllDirectories);
            Assert.Single(first);
            var firstBytes = File.ReadAllBytes(first[0]);
            Assert.Contains("attempt1", first[0], StringComparison.Ordinal);

            Write(root, "Phase2", Req(999745, "FAMILY_CYL"), 7);   // 同身份第二次

            var all = Directory.GetFiles(root, "Phase2.state.json", SearchOption.AllDirectories);
            Assert.Equal(2, all.Length);
            Assert.Equal(firstBytes, File.ReadAllBytes(first[0]));
            Assert.Contains(all, p => p.Contains("attempt2", StringComparison.Ordinal));
        }
        finally { Directory.Delete(root, true); }
    }

    // ── 正例 3：同一次求解的 P2 与 P4 落同一 attempt，manifest 成对 ────────
    [Fact]
    public void 同次求解P2与P4_落同一attempt目录()
    {
        var root = NewRoot();
        try
        {
            Write(root, "Phase2", Req(999745, "FAMILY_CYL"), 3);
            Write(root, "Phase4", Req(999745, "FAMILY_CYL"), 4);

            var p2 = Directory.GetFiles(root, "Phase2.state.json", SearchOption.AllDirectories);
            var p4 = Directory.GetFiles(root, "Phase4.state.json", SearchOption.AllDirectories);
            Assert.Single(p2);
            Assert.Single(p4);
            Assert.Equal(Path.GetDirectoryName(p2[0]), Path.GetDirectoryName(p4[0]));

            Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(p2[0])!, "Phase2.manifest.json")));
            Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(p4[0])!, "Phase4.manifest.json")));
        }
        finally { Directory.Delete(root, true); }
    }

    // ── 反例（契约保护）：显式目录 API 行为不变，仍写平铺路径 ──────────────
    [Fact]
    public void 显式目录API_行为不变_仍写平铺路径()
    {
        var root = NewRoot();
        try
        {
            var m = SolveCheckpoint.TryWriteStageTo(
                root, "Phase2", Req(999745, "FAMILY_CYL"), new ConstraintContext(),
                Tasks(2), Array.Empty<string>());

            Assert.NotNull(m);
            Assert.True(File.Exists(Path.Combine(root, "Phase2.state.json")));
            Assert.True(File.Exists(Path.Combine(root, "Phase2.manifest.json")));
        }
        finally { Directory.Delete(root, true); }
    }

    // ── 反例：目录为空 ⇒ 不落盘（与未设环境变量同一守卫） ──────────────────
    [Fact]
    public void 目录为空_不落盘()
    {
        var m = SolveCheckpoint.TryWriteStageIsolatedTo(
            string.Empty, "Phase2", Req(999745, "FAMILY_CYL"), new ConstraintContext(),
            Tasks(2), Array.Empty<string>());
        Assert.Null(m);

        var m2 = SolveCheckpoint.TryWriteStageIsolatedTo(
            null, "Phase2", Req(999745, "FAMILY_CYL"), new ConstraintContext(),
            Tasks(2), Array.Empty<string>());
        Assert.Null(m2);
    }
}