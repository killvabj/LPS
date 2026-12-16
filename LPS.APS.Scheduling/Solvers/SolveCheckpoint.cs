using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using LPS.APS.Core.Dto;

namespace LPS.APS.Scheduling.Solvers;

/// <summary>
/// **G6 检查点及失败诊断保全**（0号位 v2.30 §G6）。
///
/// <para><b>0号位 逐字要求</b>：「在隔离样本先证明实际可保存、校验和读取：固定完整 DomainSolveRequest
/// （或可验证同一对象序列化）、构建/参数/切面 manifest；P2结束及P4结束保存真实任务/身份/已落批、
/// 未排首断点、依赖、资源WORK占用与Setup、四账、PI累计、ATS或阶段真实原份额、必要约束及索引版本/恢复依据。
/// P5失败保留失败前状态、实际边及全部必要来源、真实门槛/时间/分类和错误集合……
/// 测试正常结束、主动注入失败、取消及保存文件可读性/hash、容量/时间开销，诊断文件不写正式Task/ACTIVE。」</para>
///
/// <para><b>边界（本类明确不做）</b>：</para>
/// <list type="number">
///   <item><b>默认关闭</b>：只有设置环境变量 <c>APS_SOLVE_CHECKPOINT_DIR</c> 才写盘；未设 ⇒ 每个入口
///         第一行返回，**零分配、零 I/O、零行为变化**（与既有 `APS_PHASE5_SNAPSHOT_DIR` 同纪律）。</item>
///   <item><b>只写诊断目录</b>：不写 Task、不写 ACTIVE、不碰数据库、不改任何求解结果。
///         任何异常一律吞掉并返回 <c>null</c> —— 诊断失败不得让求解失败。</item>
///   <item><b>不承诺续跑</b>：本类只做「保全 + 可校验读取」；`P5 可独立离线重放` 仍由既有
///         `APS_PHASE5_SNAPSHOT_DIR`（request/tasks/context 三件）承担，本类不重复、也不冒充可重放。</item>
///   <item><b>P2 结束时不生成 TaskDependency 草稿</b>：该对象由 P5 入口生成（`GenerateTaskDependencies`），
///         P2 时刻**尚不存在**；P2 快照只保全**依赖约束**（跨物料边、层序、未解析/重复计数），
///         真实 TaskDependency 列表在 P5 入口快照与失败快照里保全。</item>
/// </list>
///
/// <para><b>落盘形态</b>（每阶段一组，原子写 + 可校验）：</para>
/// <list type="bullet">
///   <item><c>{stage}.state.json</c> —— 本阶段全部事实；</item>
///   <item><c>{stage}.manifest.json</c> —— 构建/参数/规模/哈希（读取方据此校验，不信任文件名）。</item>
/// </list>
/// </summary>
internal static class SolveCheckpoint
{
    /// <summary>快照载体自身的模式版本（结构变更时才递增；读取方按此拒绝未知版本）。</summary>
    internal const int SchemaVersion = 2;

    /// <summary>启用开关的环境变量名（纯本进程读取）。</summary>
    internal const string DirectoryVariable = "APS_SOLVE_CHECKPOINT_DIR";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    /// <summary>是否启用（未设/空白 ⇒ 关）。</summary>
    internal static bool IsEnabled => !string.IsNullOrWhiteSpace(Directory);

    /// <summary>诊断目录（未设 ⇒ null）。</summary>
    internal static string? Directory => Environment.GetEnvironmentVariable(DirectoryVariable);

    /// <summary>
    /// 最近一次写盘失败的原因（仅供测试/排障定位；生产不读）。
    /// <para>写盘失败被吞掉是**故意的**（诊断不得影响求解），但静默会让排障无从下手 ——
    /// 故保留最后一条异常文本，不参与任何判定。</para>
    /// </summary>
    internal static string? LastErrorForTest { get; private set; }

    // ══════════════════════════════════════════════════════════════════════════
    // 写入口
    // ══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// 写一个阶段快照（P2 结束 / P4 结束）。未启用或任何异常 ⇒ 返回 <c>null</c>，**不抛**。
    /// </summary>
    internal static SolveCheckpointManifest? TryWriteStage(
        string stage,
        DomainSolveRequest request,
        ConstraintContext constraints,
        IReadOnlyList<FinalTaskDraft> tasks,
        IReadOnlyList<string> unscheduledKeys,
        IReadOnlyDictionary<string, decimal>? piCommitted = null,
        IReadOnlyDictionary<string, List<(string DemandKey, decimal ShareQty)>>? shares = null,
        IReadOnlyList<FinalTaskPeggingDraft>? dependencies = null,
        // 2026-12-12（0号位 v1.8 I-4）：三分类 Batch 逐需求诊断（MISSING/CONFLICT/UNAVAILABLE/PI_PENDING）。
        IEnumerable<string>? batchPolicyRejections = null,
        DateTime? nowUtc = null)
    {
        var root = Directory;
        if (string.IsNullOrWhiteSpace(root)) return null;

        // 2026-12-16（0号位 CYL-T-20261215-01 执行函 §3 批准）：**防覆盖隔离**。
        //   起因：Run 999622 十个域共用同一 APS_SOLVE_CHECKPOINT_DIR，落盘名为固定的
        //   `{stage}.state.json`（不含 Run/PV/Domain）⇒ 后一域原子覆盖前一域，
        //   整轮跑完只剩最后一域，G6「关键 P2/P4 现场保全」在多域下实际失效。
        //   处置：环境变量入口按 `{Run}_{PV}_{Domain}/attempt{n}` 隔离；
        //   **显式指定目录的 TryWriteStageTo 不改**（测试/探针契约保持不变）。
        var dir = ResolveIsolatedDirectory(root!, request, stage);

        return TryWriteStageTo(
            dir, stage, request, constraints, tasks, unscheduledKeys,
            piCommitted, shares, dependencies, batchPolicyRejections, nowUtc);
    }

    /// <summary>
    /// 测试钩子：与环境变量入口**同一份隔离实现**，但目录显式传入、**不读环境变量**。
    /// <para>为什么要有它：环境变量是进程级的，测试并行时会互相踩；
    /// 用本钩子可在不改他人测试、不设进程级变量的前提下验证隔离行为。</para>
    /// </summary>
    internal static SolveCheckpointManifest? TryWriteStageIsolatedTo(
        string? root,
        string stage,
        DomainSolveRequest request,
        ConstraintContext constraints,
        IReadOnlyList<FinalTaskDraft> tasks,
        IReadOnlyList<string> unscheduledKeys)
    {
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(stage)) return null;
        var dir = ResolveIsolatedDirectory(root!, request, stage);
        return TryWriteStageTo(dir, stage, request, constraints, tasks, unscheduledKeys);
    }

    /// <summary>
    /// 按 Run/PV/Domain 隔离，并对**同一身份的第二次尝试**另起 attempt 目录，绝不覆盖前件。
    /// <para>同一次求解的 P2 与 P4 落在**同一 attempt**（该目录尚无本阶段文件）；
    /// 同域再跑一次时，本阶段文件已存在 ⇒ 自动进入下一 attempt。</para>
    /// <para>兜底：attempt 用尽仍冲突时用唯一后缀，宁可多建目录也不覆盖既有证据。</para>
    /// </summary>
    private static string ResolveIsolatedDirectory(string root, DomainSolveRequest request, string stage)
    {
        string Safe(string? s)
        {
            if (string.IsNullOrWhiteSpace(s)) return "unknown";
            foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
            return s;
        }

        var run = request.ScheduleRunId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "norun";
        var pv = request.PlanVersionId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var identity = $"{run}_{pv}_{Safe(request.DomainKey)}";

        for (var attempt = 1; attempt <= 999; attempt++)
        {
            var dir = Path.Combine(root, identity,
                "attempt" + attempt.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (!File.Exists(Path.Combine(dir, stage + ".state.json"))) return dir;
        }

        return Path.Combine(root, identity, "attempt_" + Guid.NewGuid().ToString("N"));
    }

    /// <summary>
    /// 指定目录写阶段快照（测试与调用方显式指定时用；**不读环境变量**）。
    /// <para>与 <see cref="TryWriteStage"/> 同一份实现，避免诊断逻辑出现第二条路径。</para>
    /// </summary>
    internal static SolveCheckpointManifest? TryWriteStageTo(
        string? directory,
        string stage,
        DomainSolveRequest request,
        ConstraintContext constraints,
        IReadOnlyList<FinalTaskDraft> tasks,
        IReadOnlyList<string> unscheduledKeys,
        IReadOnlyDictionary<string, decimal>? piCommitted = null,
        IReadOnlyDictionary<string, List<(string DemandKey, decimal ShareQty)>>? shares = null,
        IReadOnlyList<FinalTaskPeggingDraft>? dependencies = null,
        IEnumerable<string>? batchPolicyRejections = null,
        DateTime? nowUtc = null)
    {
        var dir = directory;
        if (string.IsNullOrWhiteSpace(dir) || string.IsNullOrWhiteSpace(stage))
        {
            return null;
        }

        try
        {
            var state = BuildState(
                stage, request, constraints, tasks, unscheduledKeys,
                piCommitted, shares, dependencies, failure: null, nowUtc ?? DateTime.UtcNow,
                batchPolicyRejections: batchPolicyRejections);

            return Persist(dir!, stage, state);
        }
        catch (Exception ex)
        {
            // 诊断绝不影响求解：失败静默（目录/权限/磁盘满都在此），只留最后一条原因供排障。
            LastErrorForTest = ex.GetType().Name + ": " + ex.Message;
            return null;
        }
    }

    /// <summary>
    /// **P5 失败保全**：包住 P5 主体；正常返回原结果；抛异常（含取消）时先把**失败前状态**
    /// 落盘再原样上抛。未启用 ⇒ 直接执行，零包装。
    /// </summary>
    internal static T ExecuteWithCheckpoint<T>(
        string stage,
        DomainSolveRequest request,
        ConstraintContext constraints,
        IReadOnlyList<FinalTaskDraft> preFailureTasks,
        Func<T> body,
        DateTime? nowUtc = null)
    {
        return ExecuteWithCheckpointTo(
            Directory, stage, request, constraints, preFailureTasks, body, nowUtc);
    }

    /// <summary>
    /// 指定目录的失败保全包装（测试用；**不读环境变量**）。目录为空 ⇒ 直接执行，零包装。
    /// </summary>
    internal static T ExecuteWithCheckpointTo<T>(
        string? directory,
        string stage,
        DomainSolveRequest request,
        ConstraintContext constraints,
        IReadOnlyList<FinalTaskDraft> preFailureTasks,
        Func<T> body,
        DateTime? nowUtc = null)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return body();
        }

        try
        {
            return body();
        }
        catch (Exception ex)
        {
            TryWriteFailureTo(directory, stage, request, constraints, preFailureTasks, ex, nowUtc);
            throw;
        }
    }

    /// <summary>失败快照（公开给测试，生产只经 <see cref="ExecuteWithCheckpoint{T}"/> 调用）。</summary>
    internal static SolveCheckpointManifest? TryWriteFailure(
        string stage,
        DomainSolveRequest request,
        ConstraintContext constraints,
        IReadOnlyList<FinalTaskDraft> preFailureTasks,
        Exception exception,
        DateTime? nowUtc = null)
    {
        var root = Directory;
        if (string.IsNullOrWhiteSpace(root)) return null;

        // 与 TryWriteStage 同一隔离口径（失败快照同样不得被后续域覆盖）。
        var dir = ResolveIsolatedDirectory(root!, request, stage + ".failure");

        return TryWriteFailureTo(dir, stage, request, constraints, preFailureTasks, exception, nowUtc);
    }

    /// <summary>指定目录的失败快照（测试用；**不读环境变量**）。</summary>
    internal static SolveCheckpointManifest? TryWriteFailureTo(
        string? directory,
        string stage,
        DomainSolveRequest request,
        ConstraintContext constraints,
        IReadOnlyList<FinalTaskDraft> preFailureTasks,
        Exception exception,
        DateTime? nowUtc = null)
    {
        var dir = directory;
        if (string.IsNullOrWhiteSpace(dir) || string.IsNullOrWhiteSpace(stage))
        {
            return null;
        }

        try
        {
            var failure = new CheckpointFailure
            {
                Phase = stage,
                ExceptionType = exception.GetType().FullName ?? exception.GetType().Name,
                Message = exception.Message ?? string.Empty,
                Cancelled = exception is OperationCanceledException
            };

            var state = BuildState(
                stage + ".failure", request, constraints, preFailureTasks,
                Array.Empty<string>(), piCommitted: null, shares: null,
                dependencies: null, failure: failure, nowUtc ?? DateTime.UtcNow);

            return Persist(dir!, stage + ".failure", state);
        }
        catch
        {
            return null;
        }
    }

    // ══════════════════════════════════════════════════════════════════════════
    // 读入口（校验 manifest → 重算 state 哈希 → 反序列化）
    // ══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// 读取并校验一个阶段快照。任何不一致（缺文件/版本不符/哈希不符/反序列化失败）⇒ false + 原因，
    /// **不抛异常**。
    /// </summary>
    internal static bool TryReadStage(
        string directory,
        string stage,
        out SolveCheckpointManifest? manifest,
        out SolveCheckpointState? state,
        out string? refusal)
    {
        manifest = null;
        state = null;
        refusal = null;

        try
        {
            var manifestPath = Path.Combine(directory, stage + ".manifest.json");
            var statePath = Path.Combine(directory, stage + ".state.json");

            if (!File.Exists(manifestPath)) { refusal = "manifest 不存在"; return false; }
            if (!File.Exists(statePath)) { refusal = "state 不存在"; return false; }

            manifest = JsonSerializer.Deserialize<SolveCheckpointManifest>(
                File.ReadAllBytes(manifestPath), JsonOptions);

            if (manifest is null) { refusal = "manifest 反序列化为空"; return false; }
            if (manifest.SchemaVersion != SchemaVersion)
            {
                refusal = $"manifest 模式版本 {manifest.SchemaVersion} ≠ {SchemaVersion}";
                manifest = null;
                return false;
            }

            var bytes = File.ReadAllBytes(statePath);
            var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

            if (!string.Equals(hash, manifest.StateSha256, StringComparison.OrdinalIgnoreCase))
            {
                refusal = "state 哈希与 manifest 不符";
                manifest = null;
                return false;
            }

            if (bytes.LongLength != manifest.StateBytes)
            {
                refusal = "state 长度与 manifest 不符";
                manifest = null;
                return false;
            }

            state = JsonSerializer.Deserialize<SolveCheckpointState>(bytes, JsonOptions);
            if (state is null)
            {
                refusal = "state 反序列化为空";
                manifest = null;
                return false;
            }

            if (state.SchemaVersion != SchemaVersion)
            {
                refusal = $"state 模式版本 {state.SchemaVersion} ≠ {SchemaVersion}";
                manifest = null;
                state = null;
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            refusal = ex.GetType().Name + ": " + ex.Message;
            manifest = null;
            state = null;
            return false;
        }
    }

    // ══════════════════════════════════════════════════════════════════════════
    // 组装
    // ══════════════════════════════════════════════════════════════════════════

    private static SolveCheckpointState BuildState(
        string stage,
        DomainSolveRequest request,
        ConstraintContext constraints,
        IReadOnlyList<FinalTaskDraft> tasks,
        IReadOnlyList<string> unscheduledKeys,
        IReadOnlyDictionary<string, decimal>? piCommitted,
        IReadOnlyDictionary<string, List<(string DemandKey, decimal ShareQty)>>? shares,
        IReadOnlyList<FinalTaskPeggingDraft>? dependencies,
        CheckpointFailure? failure,
        DateTime nowUtc,
        IEnumerable<string>? batchPolicyRejections = null)
    {
        var state = new SolveCheckpointState
        {
            SchemaVersion = SchemaVersion,
            Stage = stage,
            GeneratedAtUtc = nowUtc,
            PlanVersionId = request.PlanVersionId,
            DomainKey = request.DomainKey ?? string.Empty,
            BuildVersion = BuildVersion(),
            DemandCount = request.LogicalProductionDemands?.Count ?? 0,
            ConstraintIndexVersion = SchemaVersion,
            Failure = failure
        };

        // 2026-12-12（0号位 v1.8 I-4）：三分类 Batch 逐需求诊断入库（带类别前缀，原样保留消息）。
        if (batchPolicyRejections is not null)
        {
            foreach (var line in batchPolicyRejections)
            {
                if (!string.IsNullOrWhiteSpace(line)) state.BatchPolicyRejections.Add(line);
            }
        }

        // ── 任务：按确定身份排序（同一输入两次写盘必须逐字节一致）──
        foreach (var task in tasks
                     .OrderBy(t => t.SourceDraftId, StringComparer.Ordinal)
                     .ThenBy(t => t.StageCode, StringComparer.Ordinal)
                     .ThenBy(t => t.OperationCode, StringComparer.Ordinal)
                     .ThenBy(t => t.PlannedStartTime)
                     .ThenBy(t => t.FinalDraftId, StringComparer.Ordinal))
        {
            state.Tasks.Add(new CheckpointTask
            {
                FinalDraftId = task.FinalDraftId,
                SourceDraftId = task.SourceDraftId,
                MaterialId = task.MaterialId,
                FactoryId = task.FactoryId,
                StageCode = task.StageCode,
                OperationCode = task.OperationCode,
                TaskType = task.TaskType,
                ResourceId = task.ResourceId,
                ResourceCode = task.ResourceCode,
                RouteCode = task.RouteCode,
                PathId = task.PathId,
                Quantity = task.Quantity,
                PlannedProcessQty = task.PlannedProcessQty,
                PlannedStartTime = task.PlannedStartTime,
                PlannedEndTime = task.PlannedEndTime,
                SetupTime = task.SetupTime,
                SetupSource = task.SetupSource,
                IsCriticalPath = task.IsCriticalPath,
                ExecutionBatchDraftKey = task.ExecutionBatchDraftKey,
                StageExecutionBatchDraftKey = task.StageExecutionBatchDraftKey,
                StageExecutionBatchQty = task.StageExecutionBatchQty,
                ExecutionLockId = task.ExecutionLockId,
                ExistingMESPlanReleaseId = task.ExistingMESPlanReleaseId
            });
        }

        // ── 资源 WORK 占用与 Setup（G6 逐字点名）──
        foreach (var group in state.Tasks
                     .GroupBy(t => t.ResourceId)
                     .OrderBy(g => g.Key ?? int.MinValue))
        {
            var resource = new CheckpointResource
            {
                ResourceId = group.Key,
                ResourceCode = group.Select(t => t.ResourceCode)
                    .FirstOrDefault(c => !string.IsNullOrEmpty(c)) ?? string.Empty
            };

            foreach (var t in group)
            {
                resource.Intervals.Add(new CheckpointInterval
                {
                    FinalDraftId = t.FinalDraftId,
                    Start = t.PlannedStartTime,
                    End = t.PlannedEndTime,
                    SetupMinutes = t.SetupTime,
                    Quantity = t.Quantity
                });
                resource.SetupMinutes += t.SetupTime;
            }

            resource.TaskCount = resource.Intervals.Count;
            state.Resources.Add(resource);
        }

        // ── 已落批（执行批计划）──
        foreach (var kv in constraints.ExecutionBatchPlans.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            var batch = new CheckpointBatch { ExecutionBatchKey = kv.Key };
            foreach (var entry in kv.Value)
            {
                batch.Entries.Add(new CheckpointBatchEntry
                {
                    BatchKey = entry.BatchKey,
                    NetOutputQty = entry.NetOutputQty,
                    PlannedProcessQty = entry.PlannedProcessQty
                });
            }

            state.LandedBatches.Add(batch);
        }

        // ── 未排首断点（Phase2 结构化出口登记）──
        foreach (var kv in constraints.Phase2BlockedDetails.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            state.FirstBreakpoints.Add(new CheckpointBreakpoint
            {
                DemandKey = kv.Key,
                Detail = kv.Value ?? string.Empty
            });
        }

        foreach (var key in unscheduledKeys.Distinct(StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal))
        {
            state.UnscheduledKeys.Add(key);
            if (!state.FirstBreakpoints.Any(b => string.Equals(b.DemandKey, key, StringComparison.Ordinal)))
            {
                state.FirstBreakpoints.Add(new CheckpointBreakpoint
                {
                    DemandKey = key,
                    Detail = constraints.Phase2BlockedDetails.TryGetValue(key, out var detail)
                        ? detail ?? string.Empty
                        : "(无结构化明细)"
                });
            }
        }

        // ── 依赖约束（P2 时刻尚无 TaskDependency 对象；此处保全约束侧事实）──
        state.DependencyEdges.UnresolvedEdgeCount = constraints.UnresolvedDependencyEdgeCount;
        state.DependencyEdges.DuplicateNodeKeyCount = constraints.DuplicateOperationNodeKeyCount;
        state.DependencyEdges.CrossMaterialLayerCount = constraints.CrossMaterialLayers?.Count ?? 0;
        foreach (var kv in constraints.CrossMaterialEdges.OrderBy(k => k.Key.Parent, StringComparer.Ordinal)
                     .ThenBy(k => k.Key.Child, StringComparer.Ordinal))
        {
            var ambiguous = constraints.CrossMaterialEdgeAmbiguous.Contains((kv.Key.Parent, kv.Key.Child));
            foreach (var edge in kv.Value)
            {
                state.DependencyEdges.CrossMaterialEdges.Add(new CheckpointCrossMaterialEdge
                {
                    ParentKey = edge.ParentKey,
                    ChildKey = edge.ChildKey,
                    RequiredQty = edge.RequiredQty,
                    LagMinutes = edge.LagMinutes,
                    Ambiguous = ambiguous
                });
            }
        }

        if (dependencies is not null)
        {
            foreach (var dep in dependencies
                         .OrderBy(d => d.UpstreamFinalDraftId, StringComparer.Ordinal)
                         .ThenBy(d => d.DownstreamFinalDraftId, StringComparer.Ordinal))
            {
                state.Dependencies.Add(new CheckpointDependency
                {
                    UpstreamFinalDraftId = dep.UpstreamFinalDraftId,
                    DownstreamFinalDraftId = dep.DownstreamFinalDraftId,
                    UpstreamMaterialId = dep.UpstreamMaterialId,
                    DownstreamMaterialId = dep.DownstreamMaterialId,
                    Quantity = dep.Quantity,
                    DependencyType = dep.DependencyType,
                    LagMinutes = dep.LagTime
                });
            }
        }

        // ── 四本账（G6 逐字点名）──
        foreach (var kv in constraints.SharedSupplyCommittedByEdge
                     .OrderBy(k => k.Key.Parent, StringComparer.Ordinal)
                     .ThenBy(k => k.Key.Child, StringComparer.Ordinal))
        {
            state.CommittedByEdge.Add(new CheckpointLedgerEntry
            {
                Key1 = kv.Key.Parent,
                Key2 = kv.Key.Child,
                Qty = kv.Value
            });
        }

        foreach (var kv in constraints.SharedSupplyConsumedQty.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            state.ConsumedQty.Add(new CheckpointLedgerEntry { Key1 = kv.Key, Qty = kv.Value });
        }

        foreach (var kv in constraints.SharedSupplyConsumedBySource
                     .OrderBy(k => k.Key.ChildKey, StringComparer.Ordinal)
                     .ThenBy(k => k.Key.SourceId, StringComparer.Ordinal))
        {
            state.ConsumedBySource.Add(new CheckpointLedgerEntry
            {
                Key1 = kv.Key.ChildKey,
                Key2 = kv.Key.SourceId,
                Qty = kv.Value
            });
        }

        foreach (var kv in constraints.SharedSupplyCommittedByParentSource
                     .OrderBy(k => k.Key.Parent, StringComparer.Ordinal)
                     .ThenBy(k => k.Key.Child, StringComparer.Ordinal)
                     .ThenBy(k => k.Key.SourceId, StringComparer.Ordinal))
        {
            state.CommittedByParentSource.Add(new CheckpointLedgerEntry
            {
                Key1 = kv.Key.Parent,
                Key2 = kv.Key.Child,
                Key3 = kv.Key.SourceId,
                Qty = kv.Value
            });
        }

        // ── PI 累计（P2 结束时由 Schedule 回传）──
        if (piCommitted is not null)
        {
            foreach (var kv in piCommitted.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                // 键格式由 PiStageCommitLedger.Snapshot 固定为 `PI|MaterialId|Stage`。
                var parts = kv.Key.Split('|');
                if (parts.Length != 3 || !int.TryParse(parts[1], out var materialId))
                {
                    continue;
                }

                state.PiCommitted.Add(new CheckpointPiCommitted
                {
                    Pi = parts[0],
                    MaterialId = materialId,
                    Stage = parts[2],
                    Qty = kv.Value
                });
            }
        }

        // ── ATS / 阶段真实原份额 ──
        if (shares is not null)
        {
            foreach (var kv in shares.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                foreach (var share in kv.Value)
                {
                    state.Shares.Add(new CheckpointShare
                    {
                        FinalDraftId = kv.Key,
                        DemandKey = share.DemandKey,
                        ShareQty = share.ShareQty
                    });
                }
            }
        }

        return state;
    }

    private static SolveCheckpointManifest Persist(string directory, string stage, SolveCheckpointState state)
    {
        System.IO.Directory.CreateDirectory(directory);

        var statePath = Path.Combine(directory, stage + ".state.json");
        var tempPath = statePath + "." + Guid.NewGuid().ToString("N") + ".tmp";

        byte[] bytes;
        using (var ms = new MemoryStream())
        {
            JsonSerializer.Serialize(ms, state, JsonOptions);
            bytes = ms.ToArray();
        }

        // 原子写：先写**唯一命名**的临时文件，再替换（读取方永不见半个文件；
        //   唯一名保证并发写同一目录时互不踩踏 —— 全量套件并行跑时实测过同名临时文件冲突）。
        using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            fs.Write(bytes, 0, bytes.Length);
            fs.Flush(true);
        }

        AtomicReplace(tempPath, statePath);

        var manifest = new SolveCheckpointManifest
        {
            SchemaVersion = SchemaVersion,
            Stage = stage,
            GeneratedAtUtc = state.GeneratedAtUtc,
            PlanVersionId = state.PlanVersionId,
            DomainKey = state.DomainKey,
            BuildVersion = state.BuildVersion,
            StateFile = Path.GetFileName(statePath),
            StateBytes = bytes.LongLength,
            StateSha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
            TaskCount = state.Tasks.Count,
            UnscheduledCount = state.UnscheduledKeys.Count,
            LedgerEdgeCount = state.CommittedByEdge.Count,
            DependencyCount = state.Dependencies.Count,
            Parameters = CaptureParameters()
        };

        var manifestPath = Path.Combine(directory, stage + ".manifest.json");
        var manifestTemp = manifestPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, JsonOptions);

        using (var fs = new FileStream(manifestTemp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            fs.Write(manifestBytes, 0, manifestBytes.Length);
            fs.Flush(true);
        }

        AtomicReplace(manifestTemp, manifestPath);
        return manifest;
    }

    /// <summary>
    /// 临时文件 → 目标文件。优先原子替换；被杀毒/索引短暂占用时重试；最后兜底为覆盖拷贝
    /// （仍保证内容完整，只是不再具备「瞬间可见」语义）。
    /// </summary>
    private static void AtomicReplace(string tempPath, string destinationPath)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                File.Move(tempPath, destinationPath, overwrite: true);
                return;
            }
            catch (IOException) when (attempt < 2)
            {
                System.Threading.Thread.Sleep(20);
            }
            catch (UnauthorizedAccessException) when (attempt < 2)
            {
                System.Threading.Thread.Sleep(20);
            }
        }

        File.Copy(tempPath, destinationPath, overwrite: true);
        try
        {
            File.Delete(tempPath);
        }
        catch
        {
            // 临时文件删不掉不影响结果（内容已落到目标文件）。
        }
    }

    private static Dictionary<string, string> CaptureParameters()
    {
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var name in new[]
                 {
                     DirectoryVariable,
                     "APS_PHASE5_SNAPSHOT_DIR",
                     "APS_PHASE5_SNAPSHOT_ONLY",
                     "APS_P4_OVERLAP_DIAG",
                     "APS_P5_OVERLAP_PROBE",
                     "APS_P5_XMAT_PROBE"
                 })
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrEmpty(value))
            {
                parameters[name] = value;
            }
        }

        return parameters;
    }

    private static string BuildVersion()
    {
        var assembly = typeof(SolveCheckpoint).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            return informational!;
        }

        return assembly.GetName().Version?.ToString() ?? "unknown";
    }
}

// ══════════════════════════════════════════════════════════════════════════════
// 载体（全部 public get/set：JSON 往返需要；无任何业务行为）
// ══════════════════════════════════════════════════════════════════════════════

internal sealed class SolveCheckpointManifest
{
    public int SchemaVersion { get; set; }
    public string Stage { get; set; } = string.Empty;
    public DateTime GeneratedAtUtc { get; set; }
    public int PlanVersionId { get; set; }
    public string DomainKey { get; set; } = string.Empty;
    public string BuildVersion { get; set; } = string.Empty;
    public string StateFile { get; set; } = string.Empty;
    public long StateBytes { get; set; }
    public string StateSha256 { get; set; } = string.Empty;
    public int TaskCount { get; set; }
    public int UnscheduledCount { get; set; }
    public int LedgerEdgeCount { get; set; }
    public int DependencyCount { get; set; }
    public Dictionary<string, string> Parameters { get; set; } = new(StringComparer.Ordinal);
}

internal sealed class SolveCheckpointState
{
    public int SchemaVersion { get; set; }
    public string Stage { get; set; } = string.Empty;
    public DateTime GeneratedAtUtc { get; set; }
    public int PlanVersionId { get; set; }
    public string DomainKey { get; set; } = string.Empty;
    public string BuildVersion { get; set; } = string.Empty;
    public int DemandCount { get; set; }
    public int ConstraintIndexVersion { get; set; }
    public CheckpointFailure? Failure { get; set; }
    public List<CheckpointTask> Tasks { get; set; } = new();
    public List<CheckpointResource> Resources { get; set; } = new();
    public List<CheckpointBatch> LandedBatches { get; set; } = new();
    public List<string> UnscheduledKeys { get; set; } = new();
    public List<CheckpointBreakpoint> FirstBreakpoints { get; set; } = new();

    /// <summary>
    /// 2026-12-12（0号位 v1.8 I-4）：三分类 Batch 逐需求诊断，行格式
    /// `类别|[需求键] 原文`，类别 ∈ MISSING / CONFLICT / UNAVAILABLE / PI_PENDING。
    /// </summary>
    public List<string> BatchPolicyRejections { get; set; } = new();
    public CheckpointDependencies DependencyEdges { get; set; } = new();
    public List<CheckpointDependency> Dependencies { get; set; } = new();
    public List<CheckpointLedgerEntry> CommittedByEdge { get; set; } = new();
    public List<CheckpointLedgerEntry> ConsumedQty { get; set; } = new();
    public List<CheckpointLedgerEntry> ConsumedBySource { get; set; } = new();
    public List<CheckpointLedgerEntry> CommittedByParentSource { get; set; } = new();
    public List<CheckpointPiCommitted> PiCommitted { get; set; } = new();
    public List<CheckpointShare> Shares { get; set; } = new();
}

internal sealed class CheckpointFailure
{
    public string Phase { get; set; } = string.Empty;
    public string ExceptionType { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public bool Cancelled { get; set; }
}

internal sealed class CheckpointTask
{
    public string FinalDraftId { get; set; } = string.Empty;
    public string SourceDraftId { get; set; } = string.Empty;
    public int MaterialId { get; set; }
    public int FactoryId { get; set; }
    public string StageCode { get; set; } = string.Empty;
    public string OperationCode { get; set; } = string.Empty;
    public string TaskType { get; set; } = string.Empty;
    public int? ResourceId { get; set; }
    public string ResourceCode { get; set; } = string.Empty;
    public string? RouteCode { get; set; }
    public long? PathId { get; set; }
    public decimal Quantity { get; set; }
    public decimal PlannedProcessQty { get; set; }
    public DateTime PlannedStartTime { get; set; }
    public DateTime PlannedEndTime { get; set; }
    public decimal SetupTime { get; set; }
    public string? SetupSource { get; set; }
    public bool IsCriticalPath { get; set; }
    public string? ExecutionBatchDraftKey { get; set; }
    public string? StageExecutionBatchDraftKey { get; set; }
    public decimal? StageExecutionBatchQty { get; set; }
    public long? ExecutionLockId { get; set; }
    public long? ExistingMESPlanReleaseId { get; set; }
}

internal sealed class CheckpointResource
{
    public int? ResourceId { get; set; }
    public string ResourceCode { get; set; } = string.Empty;
    public int TaskCount { get; set; }
    public decimal SetupMinutes { get; set; }
    public List<CheckpointInterval> Intervals { get; set; } = new();
}

internal sealed class CheckpointInterval
{
    public string FinalDraftId { get; set; } = string.Empty;
    public DateTime Start { get; set; }
    public DateTime End { get; set; }
    public decimal SetupMinutes { get; set; }
    public decimal Quantity { get; set; }
}

internal sealed class CheckpointBatch
{
    public string ExecutionBatchKey { get; set; } = string.Empty;
    public List<CheckpointBatchEntry> Entries { get; set; } = new();
}

internal sealed class CheckpointBatchEntry
{
    public string BatchKey { get; set; } = string.Empty;
    public decimal NetOutputQty { get; set; }
    public decimal PlannedProcessQty { get; set; }
}

internal sealed class CheckpointBreakpoint
{
    public string DemandKey { get; set; } = string.Empty;
    public string Detail { get; set; } = string.Empty;
}

internal sealed class CheckpointDependencies
{
    public int UnresolvedEdgeCount { get; set; }
    public int DuplicateNodeKeyCount { get; set; }
    public int CrossMaterialLayerCount { get; set; }
    public List<CheckpointCrossMaterialEdge> CrossMaterialEdges { get; set; } = new();
}

internal sealed class CheckpointCrossMaterialEdge
{
    public string ParentKey { get; set; } = string.Empty;
    public string ChildKey { get; set; } = string.Empty;
    public decimal RequiredQty { get; set; }
    public decimal LagMinutes { get; set; }
    public bool Ambiguous { get; set; }
}

internal sealed class CheckpointDependency
{
    public string UpstreamFinalDraftId { get; set; } = string.Empty;
    public string DownstreamFinalDraftId { get; set; } = string.Empty;
    public int UpstreamMaterialId { get; set; }
    public int DownstreamMaterialId { get; set; }
    public decimal Quantity { get; set; }
    public string DependencyType { get; set; } = string.Empty;
    public decimal LagMinutes { get; set; }
}

internal sealed class CheckpointLedgerEntry
{
    public string Key1 { get; set; } = string.Empty;
    public string? Key2 { get; set; }
    public string? Key3 { get; set; }
    public decimal Qty { get; set; }
}

internal sealed class CheckpointPiCommitted
{
    public string Pi { get; set; } = string.Empty;
    public int MaterialId { get; set; }
    public string Stage { get; set; } = string.Empty;
    public decimal Qty { get; set; }
}

internal sealed class CheckpointShare
{
    public string FinalDraftId { get; set; } = string.Empty;
    public string DemandKey { get; set; } = string.Empty;
    public decimal ShareQty { get; set; }
}
