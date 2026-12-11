using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LPS.APS.Core.Dto;

namespace LPS.APS.Application.Services.Diagnostics;

/// <summary>
/// **调用前真实输入留证**（2026-12-10，0号位 v1.4 §0.5「方案 A」正式批准实施）。
///
/// <para>用途：在真正调用 5号位 `CalculateProductionInstructionPositionsAsync` **之前**，把
/// **同一个对象**（`ProductionInstructionPositionInput[]` 与 `FrozenFactParameters`）原样落盘，
/// 供后续 L3/L6 独立对拍。**不得**由 Output 反推输入。</para>
///
/// <para>为什么必须在这里做：0号位 逐字指出当前 `06_calculator_input.json` 自标
/// `RECONSTRUCTED_SUBSET` 不合格；「A31 入口级＋代码级等效」的替代方案本轮**不批准**（除非另行书面裁决）。</para>
///
/// <para><b>硬约束（逐条对应 §0.5 原文）</b></para>
/// <list type="bullet">
/// <item>默认关闭：只有设置环境变量 <see cref="EnvVar"/> 指向目录时才写；未设置 ⇒ **零 I/O、零日志**。</item>
/// <item>只读诊断：不写业务表、不写日志表、不改 DDL、不新建 Run/PV/同步 Job。</item>
/// <item>隔离目录 + 防覆盖：每次调用建**唯一子目录**（时间戳＋Run＋PV），已存在则追加序号。</item>
/// <item>manifest 含：样本标识、构建版本、参数/输入的 SHA-256、切面与读取时点、各子集合行数。</item>
/// <item>失败即证据未通过：写 `_FAILED.txt` 并返回失败原因，**不冒充成功**；但**不抛异常**、
///       不影响生产跑批（证据缺失由调用方记 Error 日志留痕）。</item>
/// </list>
/// </summary>
internal static class PiPositionInputDump
{
    /// <summary>环境变量：留证根目录。未设置或空 ⇒ 功能关闭。</summary>
    internal const string EnvVar = "APS_PI_INPUT_DUMP_DIR";

    internal const string InputFileName = "pi_position_input.json";
    internal const string ManifestFileName = "manifest.json";
    internal const string FailedFileName = "_FAILED.txt";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        // 与 DTO 属性名一一对应（PascalCase），不做命名改写 —— 「原样」是硬要求。
    };

    /// <summary>读取环境变量指向的目录；null/空白视为关闭。</summary>
    internal static string? ResolveConfiguredDirectory()
    {
        var dir = Environment.GetEnvironmentVariable(EnvVar);
        return string.IsNullOrWhiteSpace(dir) ? null : dir.Trim();
    }

    /// <summary>
    /// 落盘一次调用前输入。返回结果对象；**从不抛异常**。
    /// </summary>
    internal static PiPositionInputDumpResult Dump(
        string directory,
        IReadOnlyList<ProductionInstructionPositionInput> inputs,
        FrozenFactParameters parameters,
        int scheduleRunId,
        int readPlanVersionId,
        int? writePlanVersionId,
        DateTime dataCutoffTime,
        DateTime? now = null)
    {
        if (string.IsNullOrWhiteSpace(directory))
            return PiPositionInputDumpResult.Skipped("目录为空");

        var at = now ?? DateTime.Now;
        try
        {
            Directory.CreateDirectory(directory);

            // ── 唯一目录：同一时刻同一 Run/PV 重复调用也不覆盖 ──
            var baseName = $"{at:yyyyMMdd_HHmmssfff}_run{scheduleRunId}_pv{readPlanVersionId}";
            var target = Path.Combine(directory, baseName);
            var seq = 1;
            while (Directory.Exists(target))
                target = Path.Combine(directory, $"{baseName}_{++seq:D2}");
            Directory.CreateDirectory(target);

            // ── 输入：原样序列化（同一实例，不拷贝、不改写） ──
            var inputJson = JsonSerializer.Serialize(inputs, JsonOptions);
            var paramJson = JsonSerializer.Serialize(parameters, JsonOptions);
            var inputBytes = Encoding.UTF8.GetBytes(inputJson);
            var paramBytes = Encoding.UTF8.GetBytes(paramJson);

            var inputPath = Path.Combine(target, InputFileName);
            File.WriteAllBytes(inputPath, inputBytes);

            var inputHash = Sha256(inputBytes);
            var paramHash = Sha256(paramBytes);

            // ── 子集合行数（用于「裁剪」自证：数量对不上＝证据被截断） ──
            var counts = new
            {
                Inputs = inputs.Count,
                StageProgress = inputs.Sum(i => i.StageProgress?.Count ?? 0),
                OperationProgress = inputs.Sum(i => i.OperationProgress?.Count ?? 0),
                PiInventories = inputs.Sum(i => i.PiInventories?.Count ?? 0),
                XcFacts = inputs.Sum(i => i.XcFacts?.Count ?? 0),
                TransitFacts = inputs.Sum(i => i.TransitFacts?.Count ?? 0),
                StagePath = inputs.Sum(i => i.StagePath?.Count ?? 0),
                CrossFactoryEdges = inputs.Sum(i => i.CrossFactoryEdges?.Count ?? 0),
                StrongFacts = inputs.Sum(i => i.StrongFacts?.Count ?? 0),
                WorkOrders = inputs.Sum(i => i.WorkOrders?.Count ?? 0),
                RoutingOperations = inputs.Sum(i => i.RoutingOperations?.Count ?? 0),
                RoutingDependencies = inputs.Sum(i => i.RoutingDependencies?.Count ?? 0),
                // 「源不可用 ≠ 真实零」：这个标记必须与输入一起留证（v1.4 §2A-(4)）。
                PiXcSourceUnavailablePis = inputs.Count(i => i.PiXcSourceUnavailable),
            };

            var manifest = new
            {
                SchemaVersion = "pi-position-input-dump/1.0",
                Purpose = "0号位 v1.4 §0.5 方案A：调用 5号位计算器前的真实输入留证（非输出反推）",
                DumpedAt = at.ToString("yyyy-MM-dd HH:mm:ss.fff"),
                ScheduleRunId = scheduleRunId,
                ReadPlanVersionId = readPlanVersionId,
                WritePlanVersionId = writePlanVersionId,
                DataCutoffTime = dataCutoffTime.ToString("yyyy-MM-dd HH:mm:ss.fff"),
                Build = BuildInfo(),
                Files = new { Input = InputFileName },
                Hash = new { Algorithm = "SHA-256", Input = inputHash, Parameters = paramHash, Combined = Sha256(inputBytes, paramBytes) },
                Counts = counts,
                Notice = "输入为同一内存对象原样序列化；任何裁剪/重建都会使本证据不成立。",
            };
            File.WriteAllText(
                Path.Combine(target, ManifestFileName),
                JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(false));

            return PiPositionInputDumpResult.Succeeded(target, inputHash, paramHash, inputs.Count);
        }
        catch (Exception ex)
        {
            // 证据失败不拖垮跑批：写失败标记 + 返回原因，由调用方记 Error。
            var failPath = TryWriteFailureMarker(directory, at, scheduleRunId, readPlanVersionId, ex);
            return PiPositionInputDumpResult.Failed(ex.Message, failPath);
        }
    }

    private static string? TryWriteFailureMarker(
        string directory, DateTime at, int scheduleRunId, int pv, Exception ex)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, $"_FAILED_{at:yyyyMMdd_HHmmssfff}_run{scheduleRunId}_pv{pv}.txt");
            File.WriteAllText(
                path,
                $"落盘失败（该样本证据不成立，不得当成功）：{ex.GetType().Name}: {ex.Message}{Environment.NewLine}" +
                $"{ex.StackTrace}{Environment.NewLine}",
                new UTF8Encoding(false));
            return path;
        }
        catch
        {
            return null;   // 连失败标记都写不了：静默，交由调用方的 Error 日志留痕。
        }
    }

    private static string Sha256(params byte[][] parts)
    {
        using var sha = SHA256.Create();
        foreach (var part in parts)
            sha.TransformBlock(part, 0, part.Length, null, 0);
        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return Convert.ToHexString(sha.Hash!).ToLowerInvariant();
    }

    private static string BuildInfo()
    {
        try
        {
            var asm = typeof(PiPositionInputDump).Assembly;
            var informational = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            var fileVersion = asm.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version;
            return $"{asm.GetName().Name} {asm.GetName().Version} (file={fileVersion ?? "?"}, informational={informational ?? "?"})";
        }
        catch
        {
            return "unknown";
        }
    }
}

/// <summary>落盘结果（成功/跳过/失败）。</summary>
internal readonly record struct PiPositionInputDumpResult(
    bool IsSuccess,
    bool WasSkipped,
    string? Directory,
    string? InputHash,
    string? ParametersHash,
    int InputCount,
    string? FailureReason,
    string? FailureMarkerPath)
{
    internal static PiPositionInputDumpResult Skipped(string reason) =>
        new(false, true, null, null, null, 0, reason, null);

    internal static PiPositionInputDumpResult Succeeded(
        string dir, string inputHash, string paramHash, int count) =>
        new(true, false, dir, inputHash, paramHash, count, null, null);

    internal static PiPositionInputDumpResult Failed(string reason, string? markerPath) =>
        new(false, false, null, null, null, 0, reason, markerPath);
}
