using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **0号位 v2.30 §G6 验收**：检查点及失败诊断保全。
///
/// <para>逐条对应原文：</para>
/// <list type="number">
///   <item>「P2结束及P4结束保存真实任务/身份/已落批、未排首断点、依赖、资源WORK占用与Setup、四账、PI累计、
///         ATS或阶段真实原份额、必要约束及索引版本/恢复依据」——<see cref="P2快照_可保存可校验可读回_四账与份额一致"/>；</item>
///   <item>「P5失败保留失败前状态……错误集合」——<see cref="P5失败_先保全失败前状态再原样上抛"/>；
///         「取消」——<see cref="取消_同样保全并标记为取消"/>；</item>
///   <item>「保存文件可读性/hash」——<see cref="篡改状态文件_读回失败且不抛"/></item>
///   <item>「容量/时间开销」——<see cref="大任务量_写盘有界且随规模增长"/></item>
///   <item>「诊断文件不写正式Task/ACTIVE」——<see cref="只写诊断目录_不产生其它文件"/>＋本类全程不连库。</item>
/// </list>
///
/// <para>纯内存 + 临时目录；不连库、不跑求解器。</para>
/// </summary>
public sealed class K06G6CheckpointTests
{
    private const string EnvVar = SolveCheckpoint.DirectoryVariable;

    private static readonly DateTime FixedNow = new(2026, 12, 9, 10, 0, 0, DateTimeKind.Utc);

    // ── 1) 未启用：零写入、零异常 ─────────────────────────────────────────────
    [Fact]
    public void 未启用时不写盘_返回null()
    {
        var previous = Environment.GetEnvironmentVariable(EnvVar);
        Environment.SetEnvironmentVariable(EnvVar, null);
        try
        {
            var manifest = SolveCheckpoint.TryWriteStage(
                "Phase2", Request(), Constraints(), Tasks(2), new[] { "D1" }, nowUtc: FixedNow);

            Assert.Null(manifest);
            Assert.False(SolveCheckpoint.IsEnabled);
        }
        finally
        {
            Environment.SetEnvironmentVariable(EnvVar, previous);
        }
    }

    // ── 2) P2 结束快照：任务/身份/已落批/未排首断点/资源WORK+Setup/四账/PI/份额 ──
    [Fact]
    public void P2快照_可保存可校验可读回_四账与份额一致()
    {
        var dir = NewDirectory();
        var previous = Environment.GetEnvironmentVariable(EnvVar);
        try
        {
            var constraints = Constraints();
            var tasks = Tasks(2);
            var piCommitted = new Dictionary<string, decimal>(StringComparer.Ordinal)
            {
                ["PI-1|901|S10"] = 30m
            };
            var shares = new Dictionary<string, List<(string DemandKey, decimal ShareQty)>>(StringComparer.Ordinal)
            {
                [tasks[0].FinalDraftId] = new List<(string DemandKey, decimal ShareQty)>
                {
                    ("D1", 12m), ("D2", 8m)
                }
            };

            var written = SolveCheckpoint.TryWriteStageTo(
                dir, "Phase2", Request(), constraints, tasks, new[] { "D9" },
                piCommitted, shares,
                batchPolicyRejections: new[]
                {
                    "MISSING|[D9] BATCH_POLICY_MISSING",
                    "CONFLICT|[D9] BATCH_POLICY_CONFLICT"
                },
                nowUtc: FixedNow);

            Assert.NotNull(written);
            Assert.Equal(SolveCheckpoint.SchemaVersion, written!.SchemaVersion);
            Assert.Equal(2, written.TaskCount);
            Assert.Equal(1, written.UnscheduledCount);
            Assert.Equal(1, written.LedgerEdgeCount);
            Assert.False(string.IsNullOrWhiteSpace(written.BuildVersion));
            Assert.Equal(FixedNow, written.GeneratedAtUtc);
            Assert.Equal("G6-DOMAIN", written.DomainKey);

            Assert.True(SolveCheckpoint.TryReadStage(
                dir, "Phase2", out var manifest, out var state, out var refusal), refusal);
            Assert.NotNull(manifest);
            Assert.NotNull(state);
            Assert.Equal(written.StateSha256, manifest!.StateSha256);

            // 任务身份 + 资源 WORK/Setup
            var task = Assert.Single(state!.Tasks, t => t.FinalDraftId == tasks[0].FinalDraftId);
            Assert.Equal("STAGE-A", task.StageCode);
            Assert.Equal("OP10", task.OperationCode);
            Assert.Equal(1001, task.ResourceId);
            Assert.Equal(5m, task.SetupTime);
            Assert.Equal("EB|1", task.ExecutionBatchDraftKey);

            var resource = Assert.Single(state.Resources);
            Assert.Equal(1001, resource.ResourceId);
            Assert.Equal(2, resource.TaskCount);
            Assert.Equal(10m, resource.SetupMinutes);

            // 已落批
            var batch = Assert.Single(state.LandedBatches);
            Assert.Equal("EB|1", batch.ExecutionBatchKey);
            Assert.Equal(60m, Assert.Single(batch.Entries).NetOutputQty);

            // 未排首断点（结构化明细）
            Assert.Equal("D9", Assert.Single(state.UnscheduledKeys));
            Assert.Contains(state.FirstBreakpoints, b => b.DemandKey == "D9" && b.Detail.Contains("缺料"));

            // 四本账
            Assert.Equal(40m, Assert.Single(state.CommittedByEdge).Qty);
            Assert.Equal(40m, Assert.Single(state.ConsumedQty).Qty);
            Assert.Equal(40m, Assert.Single(state.ConsumedBySource).Qty);
            Assert.Equal(40m, Assert.Single(state.CommittedByParentSource).Qty);

            // 依赖约束（跨物料边 + 未解析计数）
            Assert.Equal(3, state.DependencyEdges.UnresolvedEdgeCount);
            var edge = Assert.Single(state.DependencyEdges.CrossMaterialEdges);
            Assert.Equal("P", edge.ParentKey);
            Assert.Equal("C", edge.ChildKey);
            Assert.Equal(40m, edge.RequiredQty);

            // PI 累计
            var pi = Assert.Single(state.PiCommitted);
            Assert.Equal("PI-1", pi.Pi);
            Assert.Equal(901, pi.MaterialId);
            Assert.Equal("S10", pi.Stage);
            Assert.Equal(30m, pi.Qty);

            // 2026-12-12（0号位 v1.9 I-4）：三分类 Batch 逐需求**真的落盘并读回**（非只改签名）。
            Assert.Equal(2, state!.BatchPolicyRejections.Count);
            Assert.Contains("MISSING|[D9] BATCH_POLICY_MISSING", state.BatchPolicyRejections);
            Assert.Contains("CONFLICT|[D9] BATCH_POLICY_CONFLICT", state.BatchPolicyRejections);

            // 份额
            Assert.Equal(2, state.Shares.Count);
            Assert.Equal(20m, state.Shares.Sum(s => s.ShareQty));
        }
        finally
        {
            Environment.SetEnvironmentVariable(EnvVar, previous);
            TryDelete(dir);
        }
    }

    // ── 3) 确定性：同一输入两次写盘逐字节一致 ────────────────────────────────
    [Fact]
    public void 同一输入两次写_字节一致()
    {
        var dir = NewDirectory();
        var previous = Environment.GetEnvironmentVariable(EnvVar);
        try
        {
            SolveCheckpoint.TryWriteStageTo(dir, "Phase4", Request(), Constraints(), Tasks(5), Array.Empty<string>(), nowUtc: FixedNow);
            var first = File.ReadAllBytes(Path.Combine(dir, "Phase4.state.json"));

            SolveCheckpoint.TryWriteStageTo(dir, "Phase4", Request(), Constraints(), Tasks(5), Array.Empty<string>(), nowUtc: FixedNow);
            var second = File.ReadAllBytes(Path.Combine(dir, "Phase4.state.json"));

            Assert.Equal(first, second);
        }
        finally
        {
            Environment.SetEnvironmentVariable(EnvVar, previous);
            TryDelete(dir);
        }
    }

    // ── 4) 可读性/hash：被篡改必须拒绝，且不抛 ───────────────────────────────
    [Fact]
    public void 篡改状态文件_读回失败且不抛()
    {
        var dir = NewDirectory();
        var previous = Environment.GetEnvironmentVariable(EnvVar);
        try
        {
            Assert.NotNull(SolveCheckpoint.TryWriteStageTo(
                dir, "Phase2", Request(), Constraints(), Tasks(2), Array.Empty<string>(), nowUtc: FixedNow));

            var statePath = Path.Combine(dir, "Phase2.state.json");
            var bytes = File.ReadAllBytes(statePath);
            bytes[bytes.Length / 2] ^= 0xFF;
            File.WriteAllBytes(statePath, bytes);

            var ok = SolveCheckpoint.TryReadStage(dir, "Phase2", out var manifest, out var state, out var refusal);
            Assert.False(ok);
            Assert.Null(manifest);
            Assert.Null(state);
            Assert.False(string.IsNullOrWhiteSpace(refusal));
        }
        finally
        {
            Environment.SetEnvironmentVariable(EnvVar, previous);
            TryDelete(dir);
        }
    }

    // ── 4.1) 版本不符：manifest 模式版本改变 ⇒ 拒绝加载（0号位 v1.5 G6「版本/…失败闭锁」）──
    [Fact]
    public void manifest版本不符_拒绝加载()
    {
        var dir = NewDirectory();
        var previous = Environment.GetEnvironmentVariable(EnvVar);
        try
        {
            Assert.NotNull(SolveCheckpoint.TryWriteStageTo(
                dir, "Phase2", Request(), Constraints(), Tasks(2), Array.Empty<string>(), nowUtc: FixedNow));

            var manifestPath = Path.Combine(dir, "Phase2.manifest.json");
            var node = JsonNode.Parse(File.ReadAllText(manifestPath))!;
            node["SchemaVersion"] = SolveCheckpoint.SchemaVersion + 1;
            File.WriteAllText(manifestPath, node.ToJsonString());

            var ok = SolveCheckpoint.TryReadStage(dir, "Phase2", out var manifest, out var state, out var refusal);
            Assert.False(ok, "版本不符必须拒绝加载");
            Assert.Null(manifest);
            Assert.Null(state);
            Assert.Contains("模式版本", refusal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(EnvVar, previous);
            TryDelete(dir);
        }
    }

    // ── 4.2) 缺必需字段：manifest 丢失 StateSha256 ⇒ 校验不过，拒绝加载 ──────
    [Fact]
    public void manifest缺必需字段_拒绝加载()
    {
        var dir = NewDirectory();
        var previous = Environment.GetEnvironmentVariable(EnvVar);
        try
        {
            Assert.NotNull(SolveCheckpoint.TryWriteStageTo(
                dir, "Phase2", Request(), Constraints(), Tasks(2), Array.Empty<string>(), nowUtc: FixedNow));

            var manifestPath = Path.Combine(dir, "Phase2.manifest.json");
            var node = JsonNode.Parse(File.ReadAllText(manifestPath))!;
            node.AsObject().Remove("StateSha256");
            File.WriteAllText(manifestPath, node.ToJsonString());

            var ok = SolveCheckpoint.TryReadStage(dir, "Phase2", out var manifest, out var state, out var refusal);
            Assert.False(ok, "缺必需字段必须拒绝加载");
            Assert.Null(manifest);
            Assert.Null(state);
            Assert.False(string.IsNullOrWhiteSpace(refusal));
        }
        finally
        {
            Environment.SetEnvironmentVariable(EnvVar, previous);
            TryDelete(dir);
        }
    }

    // ── 4.3) 独立进程加载：一次 testhost 写、另一次 testhost 读（0号位 v1.5 G6「独立进程重放」）──
    [Fact]
    public void 跨进程_写入()
    {
        var dir = Environment.GetEnvironmentVariable("APS_G6_XP_DIR");
        if (string.IsNullOrWhiteSpace(dir)
            || !string.Equals(Environment.GetEnvironmentVariable("APS_G6_XP_MODE"), "write", StringComparison.Ordinal))
        {
            return;   // 未指定模式 ⇒ 跳过（不写盘）
        }

        Directory.CreateDirectory(dir!);
        var written = SolveCheckpoint.TryWriteStageTo(
            dir!, "Phase2", Request(), Constraints(), Tasks(2), new[] { "D9" }, nowUtc: FixedNow);

        Assert.NotNull(written);
        Assert.Equal(SolveCheckpoint.SchemaVersion, written!.SchemaVersion);
    }

    [Fact]
    public void 跨进程_读回()
    {
        var dir = Environment.GetEnvironmentVariable("APS_G6_XP_DIR");
        if (string.IsNullOrWhiteSpace(dir)
            || !string.Equals(Environment.GetEnvironmentVariable("APS_G6_XP_MODE"), "read", StringComparison.Ordinal))
        {
            return;   // 未指定模式 ⇒ 跳过
        }

        Assert.True(SolveCheckpoint.TryReadStage(dir!, "Phase2", out var manifest, out var state, out var refusal), refusal);
        Assert.NotNull(manifest);
        Assert.Equal(FixedNow, manifest!.GeneratedAtUtc);
        Assert.NotNull(state);
        Assert.Equal(2, state!.Tasks.Count);
        Assert.Equal("D9", Assert.Single(state.UnscheduledKeys));
    }

    // ── 5) 主动注入失败：先保全失败前状态，再原样上抛 ────────────────────────
    [Fact]
    public void P5失败_先保全失败前状态再原样上抛()
    {
        var dir = NewDirectory();
        var previous = Environment.GetEnvironmentVariable(EnvVar);
        try
        {
            var tasks = Tasks(3);
            var thrown = Assert.Throws<InvalidOperationException>(() =>
                SolveCheckpoint.ExecuteWithCheckpointTo<int>(
                    dir, "Phase5", Request(), Constraints(), tasks,
                    () => throw new InvalidOperationException("注入的 P5 失败"),
                    FixedNow));

            Assert.Equal("注入的 P5 失败", thrown.Message);

            Assert.True(SolveCheckpoint.TryReadStage(
                dir, "Phase5.failure", out _, out var state, out var refusal), refusal);

            Assert.NotNull(state!.Failure);
            Assert.Equal("Phase5", state.Failure!.Phase);
            Assert.Contains("InvalidOperationException", state.Failure.ExceptionType);
            Assert.Equal("注入的 P5 失败", state.Failure.Message);
            Assert.False(state.Failure.Cancelled);

            // 失败前状态：真实任务原样在里面（不是汇总数）
            Assert.Equal(3, state.Tasks.Count);
            Assert.Equal(tasks.Select(t => t.FinalDraftId).OrderBy(x => x, StringComparer.Ordinal),
                         state.Tasks.Select(t => t.FinalDraftId).OrderBy(x => x, StringComparer.Ordinal));
        }
        finally
        {
            Environment.SetEnvironmentVariable(EnvVar, previous);
            TryDelete(dir);
        }
    }

    // ── 6) 取消：同样保全，并标记为取消 ──────────────────────────────────────
    [Fact]
    public void 取消_同样保全并标记为取消()
    {
        var dir = NewDirectory();
        var previous = Environment.GetEnvironmentVariable(EnvVar);
        try
        {
            Assert.Throws<OperationCanceledException>(() =>
                SolveCheckpoint.ExecuteWithCheckpointTo<int>(
                    dir, "Phase5", Request(), Constraints(), Tasks(1),
                    () => throw new OperationCanceledException("用户取消"),
                    FixedNow));

            Assert.True(SolveCheckpoint.TryReadStage(
                dir, "Phase5.failure", out _, out var state, out var refusal), refusal);
            Assert.True(state!.Failure!.Cancelled);
        }
        finally
        {
            Environment.SetEnvironmentVariable(EnvVar, previous);
            TryDelete(dir);
        }
    }

    // ── 7) 容量/时间开销 ────────────────────────────────────────────────────
    [Fact]
    public void 大任务量_写盘有界且随规模增长()
    {
        var dir = NewDirectory();
        var previous = Environment.GetEnvironmentVariable(EnvVar);
        try
        {
            const int count = 20000;
            var tasks = Tasks(count);
            var watch = Stopwatch.StartNew();
            var manifest = SolveCheckpoint.TryWriteStageTo(
                dir, "Phase4", Request(), Constraints(), tasks, Array.Empty<string>(), nowUtc: FixedNow);
            watch.Stop();

            Assert.True(manifest is not null, SolveCheckpoint.LastErrorForTest);
            Assert.Equal(count, manifest!.TaskCount);
            Assert.True(manifest.StateBytes > 1_000_000,
                $"20k 任务快照应大于 1MB，实际 {manifest.StateBytes} 字节");
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20),
                $"20k 任务写盘耗时 {watch.Elapsed.TotalSeconds:F2}s 超出 20s 上限");

            Assert.True(SolveCheckpoint.TryReadStage(dir, "Phase4", out _, out var state, out var refusal), refusal);
            Assert.Equal(count, state!.Tasks.Count);
        }
        finally
        {
            Environment.SetEnvironmentVariable(EnvVar, previous);
            TryDelete(dir);
        }
    }

    // ── 8) 诊断文件不写正式 Task/ACTIVE：目录里只有 state/manifest ────────────
    [Fact]
    public void 只写诊断目录_不产生其它文件()
    {
        var dir = NewDirectory();
        var previous = Environment.GetEnvironmentVariable(EnvVar);
        try
        {
            Assert.NotNull(SolveCheckpoint.TryWriteStageTo(
                dir, "Phase2", Request(), Constraints(), Tasks(2), Array.Empty<string>(), nowUtc: FixedNow));

            var names = Directory.GetFiles(dir).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToArray();

            // 只允许本阶段的 state/manifest（以及极端情况下未及清理的临时件）；不得冒出业务文件。
            Assert.All(names, n => Assert.StartsWith("Phase2.", n, StringComparison.Ordinal));
            Assert.Contains("Phase2.manifest.json", names);
            Assert.Contains("Phase2.state.json", names);

            // 内容里没有任何 ACTIVE / 正式表写入语义
            var text = File.ReadAllText(Path.Combine(dir, "Phase2.state.json"));
            Assert.DoesNotContain("ACTIVE", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("INSERT", text, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.SetEnvironmentVariable(EnvVar, previous);
            TryDelete(dir);
        }
    }

    // ══════════════════════════════════════════════════════════════════════════
    // 夹具
    // ══════════════════════════════════════════════════════════════════════════

    private static DomainSolveRequest Request() => new()
    {
        PlanVersionId = 7,
        DomainKey = "G6-DOMAIN",
        LogicalProductionDemands = new List<LogicalProductionDemand>()
    };

    private static ConstraintContext Constraints()
    {
        var constraints = new ConstraintContext();

        // 四本账：同一点、同一量（对称口径）
        constraints.SharedSupplyCommittedByEdge[("P", "C")] = 40m;
        constraints.SharedSupplyConsumedQty["C"] = 40m;
        constraints.SharedSupplyConsumedBySource[("C", "LINEAGE:1")] = 40m;
        constraints.SharedSupplyCommittedByParentSource[("P", "C", "LINEAGE:1")] = 40m;

        // 跨物料边 + 未解析依赖计数
        constraints.CrossMaterialEdges[("P", "C")] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = "P", ChildKey = "C", RequiredQty = 40m, LagMinutes = 0m }
        };
        constraints.UnresolvedDependencyEdgeCount = 3;
        constraints.DuplicateOperationNodeKeyCount = 0;

        // 已落批
        constraints.ExecutionBatchPlans["EB|1"] = new List<ExecutionBatchPlanEntry>
        {
            new("B-001", 60m, 60m)
        };

        // 未排首断点
        constraints.Phase2BlockedDetails["D9"] = "缺料：子件 C 无可用供给";

        return constraints;
    }

    private static List<FinalTaskDraft> Tasks(int count)
    {
        var tasks = new List<FinalTaskDraft>(count);
        var start = new DateTime(2026, 12, 10, 8, 0, 0);

        for (var i = 0; i < count; i++)
        {
            tasks.Add(new FinalTaskDraft
            {
                FinalDraftId = "FD-" + i.ToString("D6"),
                SourceDraftId = "D" + (i % 3 + 1),
                MaterialId = 900 + i % 3,
                FactoryId = 1,
                StageCode = "STAGE-A",
                OperationCode = "OP10",
                TaskType = "NEW_REQUIREMENT",
                ResourceId = 1001,
                ResourceCode = "R1001",
                RouteCode = "RT-1",
                PathId = 1,
                Quantity = 10m,
                PlannedProcessQty = 10m,
                PlannedStartTime = start.AddMinutes(i * 5),
                PlannedEndTime = start.AddMinutes(i * 5 + 4),
                SetupTime = 5m,
                SetupSource = "EXACT",
                ExecutionBatchDraftKey = "EB|1",
                StageExecutionBatchDraftKey = "SEB|EB|1|STAGE-A"
            });
        }

        return tasks;
    }

    private static string NewDirectory()
        => Path.Combine(Path.GetTempPath(), "aps_g6_" + Guid.NewGuid().ToString("N"));

    private static void TryDelete(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch
        {
            // 临时目录清理失败不影响结论。
        }
    }
}
