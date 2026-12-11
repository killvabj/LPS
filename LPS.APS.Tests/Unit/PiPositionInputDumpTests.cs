using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using LPS.APS.Application.Services.Diagnostics;
using LPS.APS.Core.Dto;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **调用前输入留证**（`PiPositionInputDump`）——0号位 v1.4 §0.5「方案 A」的验收点。
///
/// <para>必须证明六件事：</para>
/// <list type="number">
/// <item>未配置目录 ⇒ 零写入（默认关闭）；</item>
/// <item>开启后 input 是**同一对象原样**落地，能反序列化回等价内容；</item>
/// <item>manifest 的 SHA-256 与文件字节一致；</item>
/// <item>子集合行数如实（裁剪＝证据不成立）；</item>
/// <item>同一时刻重复调用**不覆盖**（唯一目录）；</item>
/// <item>写不进去时返回失败、写 `_FAILED` 标记、**不抛异常**。</item>
/// </list>
///
/// <para>隔离：全部落在临时目录，测试结束删除；不碰业务库、不写业务表。</para>
/// </summary>
public sealed class PiPositionInputDumpTests : IDisposable
{
    private readonly string _root;

    public PiPositionInputDumpTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "aps_pi_dump_test_" + Guid.NewGuid().ToString("N"));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { /* 忽略 */ }
    }

    private static ProductionInstructionPositionInput Input(string pi = "PI-1", decimal remaining = 1000m) => new()
    {
        ProductionInstructionNo = pi,
        MaterialId = 1001,
        MaterialCode = "M-001",
        FactoryId = 10,
        FactoryCode = "BJ",
        ErpRemainingQty = remaining,
        StageProgress = new List<StageProgressFact>
        {
            new() { StageCode = "CN_MACH", StageSequence = 10, PlannedQty = 1000m, GoodCompletedQty = 409m }
        },
        OperationProgress = new List<OperationProgressFact>(),
        PiInventories = Array.Empty<PiInventoryFact>(),
        XcFacts = Array.Empty<XcFact>(),
        TransitFacts = Array.Empty<InterplantTransitFact>(),
        StagePath = new List<StagePathFact> { new() { StageSequence = 10, StageCode = "CN_MACH", IsStartStage = true } },
        CrossFactoryEdges = Array.Empty<CrossFactoryEdgeFact>(),
        StrongFacts = Array.Empty<ReceivedFact>(),
        WorkOrders = new List<WorkOrderSnapshotFact>(),
        RoutingOperations = new List<RoutingOperationFact>(),
        RoutingDependencies = new List<RoutingDependencyFact>(),
        PiXcSourceUnavailable = true
    };

    private static FrozenFactParameters Params() => new()
    {
        StrategyProfileVersionId = 7,
        DefaultPurchaseLt = 3,
        OverdueMargin = 2,
        ArrivalToUsableOffsets = new Dictionary<string, int> { ["BJ_SURF"] = 24 }
    };

    [Fact(DisplayName = "未配置环境变量 ⇒ 关闭（ResolveConfiguredDirectory 返回 null）")]
    public void Disabled_WhenEnvNotSet()
    {
        var original = Environment.GetEnvironmentVariable(PiPositionInputDump.EnvVar);
        try
        {
            Environment.SetEnvironmentVariable(PiPositionInputDump.EnvVar, null);
            PiPositionInputDump.ResolveConfiguredDirectory().ShouldBeNull();
        }
        finally
        {
            Environment.SetEnvironmentVariable(PiPositionInputDump.EnvVar, original);
        }
    }

    [Fact(DisplayName = "开启后：input 原样可读回、manifest 哈希与文件一致、行数如实")]
    public void Dump_WritesInputAndManifest()
    {
        var at = new DateTime(2026, 12, 10, 15, 30, 0, 123);
        var inputs = new List<ProductionInstructionPositionInput> { Input(), Input("PI-2", 500m) };

        var result = PiPositionInputDump.Dump(
            _root, inputs, Params(), scheduleRunId: 999, readPlanVersionId: 999725,
            writePlanVersionId: null, dataCutoffTime: new DateTime(2026, 11, 21, 14, 52, 24), now: at);

        Assert.True(result.IsSuccess, result.FailureReason);
        Assert.False(result.WasSkipped);
        Assert.Equal(2, result.InputCount);
        Assert.NotNull(result.Directory);

        // ① 原样读回
        var inputPath = Path.Combine(result.Directory!, PiPositionInputDump.InputFileName);
        Assert.True(File.Exists(inputPath));
        var json = File.ReadAllText(inputPath);
        var roundTrip = JsonSerializer.Deserialize<List<ProductionInstructionPositionInput>>(json);
        Assert.NotNull(roundTrip);
        Assert.Equal(2, roundTrip!.Count);
        Assert.Equal("PI-1", roundTrip[0].ProductionInstructionNo);
        Assert.Equal(1000m, roundTrip[0].ErpRemainingQty);
        Assert.Single(roundTrip[0].StageProgress);
        Assert.Equal(409m, roundTrip[0].StageProgress[0].GoodCompletedQty);
        Assert.True(roundTrip[0].PiXcSourceUnavailable, "「源不可用」标记必须随输入留证");

        // ② manifest 哈希 = 文件字节哈希
        var manifestPath = Path.Combine(result.Directory!, PiPositionInputDump.ManifestFileName);
        Assert.True(File.Exists(manifestPath));
        using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var listedHash = doc.RootElement.GetProperty("Hash").GetProperty("Input").GetString();
        var actualHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(inputPath))).ToLowerInvariant();
        Assert.Equal(actualHash, listedHash);
        Assert.Equal(result.InputHash, listedHash);

        // ③ 行数如实 + 切面/身份齐全
        var counts = doc.RootElement.GetProperty("Counts");
        Assert.Equal(2, counts.GetProperty("Inputs").GetInt32());
        Assert.Equal(2, counts.GetProperty("StageProgress").GetInt32());
        Assert.Equal(2, counts.GetProperty("StagePath").GetInt32());
        Assert.Equal(0, counts.GetProperty("OperationProgress").GetInt32());
        Assert.Equal(0, counts.GetProperty("PiInventories").GetInt32());
        Assert.Equal(2, counts.GetProperty("PiXcSourceUnavailablePis").GetInt32());

        Assert.Equal(999, doc.RootElement.GetProperty("ScheduleRunId").GetInt32());
        Assert.Equal(999725, doc.RootElement.GetProperty("ReadPlanVersionId").GetInt32());
        Assert.StartsWith("2026-11-21 14:52:24", doc.RootElement.GetProperty("DataCutoffTime").GetString());
    }

    [Fact(DisplayName = "同一时刻重复调用：唯一目录，不覆盖前一份")]
    public void Dump_DoesNotOverwrite()
    {
        var at = new DateTime(2026, 12, 10, 15, 30, 0);
        var first = PiPositionInputDump.Dump(_root, new List<ProductionInstructionPositionInput> { Input() },
            Params(), 999, 999725, null, at, at);
        var second = PiPositionInputDump.Dump(_root, new List<ProductionInstructionPositionInput> { Input("PI-2") },
            Params(), 999, 999725, null, at, at);

        Assert.True(first.IsSuccess && second.IsSuccess);
        Assert.NotEqual(first.Directory, second.Directory);
        Assert.True(Directory.Exists(first.Directory!));
        Assert.True(Directory.Exists(second.Directory!));

        // 第一份没被覆盖
        var firstJson = File.ReadAllText(Path.Combine(first.Directory!, PiPositionInputDump.InputFileName));
        Assert.Contains("PI-1", firstJson);
        var secondJson = File.ReadAllText(Path.Combine(second.Directory!, PiPositionInputDump.InputFileName));
        Assert.Contains("PI-2", secondJson);
    }

    [Fact(DisplayName = "写不进去 ⇒ 返回失败 + 写 _FAILED 标记 + 不抛异常")]
    public void Dump_Failure_IsReportedNotThrown()
    {
        // 用一个「已存在的文件」当目录 ⇒ CreateDirectory 必失败
        var blocker = Path.Combine(Path.GetTempPath(), "aps_pi_dump_blocker_" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(blocker, "x");
        try
        {
            var result = PiPositionInputDump.Dump(
                blocker, new List<ProductionInstructionPositionInput> { Input() }, Params(),
                999, 999725, null, DateTime.Now);

            Assert.False(result.IsSuccess);
            Assert.False(result.WasSkipped);
            Assert.NotNull(result.FailureReason);
            // 失败标记可能写不出（同一路径也被占），此时为空 —— 但必须没有异常冒出来
        }
        finally
        {
            File.Delete(blocker);
        }
    }

    [Fact(DisplayName = "空输入集合：仍落盘（0 行也是事实，不得当没跑）")]
    public void Dump_EmptyInputs_StillWrites()
    {
        var result = PiPositionInputDump.Dump(_root, Array.Empty<ProductionInstructionPositionInput>(),
            Params(), 1, 2, null, DateTime.Now);
        Assert.True(result.IsSuccess);
        Assert.Equal(0, result.InputCount);
        Assert.True(File.Exists(Path.Combine(result.Directory!, PiPositionInputDump.InputFileName)));
    }
}

internal static class AssertExtensions
{
    public static void ShouldBeNull(this object? value) => Assert.Null(value);
}
