using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using LPS.APS.Application.Services.Diagnostics;
using LPS.APS.Core.Dto;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **Received 字段（`ErpReceivedQty`）的输入与留证语义**——0号位 v1.3 §11.1 方案 A。
///
/// <para>他要求的验收点：**dump 必须包含该值，并体现 null 与 0 的差别**（实测序列化，不能假定自动成功）。</para>
///
/// <para>三值语义：NULL＝源缺失（不是 0）；0＝真实无收讫；&gt;0＝真实已收讫。
/// 不得用 `R + D` 反推原量 N（§11.1 明令，不再要 N 字段）。</para>
/// </summary>
public sealed class ErpReceivedQtyInputTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "aps_received_test_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { /* ignore */ }
    }

    private static ProductionInstructionPositionInput Input(string pi, decimal remaining, decimal? received) => new()
    {
        ProductionInstructionNo = pi,
        MaterialId = 1001,
        MaterialCode = "MAT-1",
        FactoryId = 10,
        FactoryCode = "CN",
        ErpRemainingQty = remaining,
        ErpReceivedQty = received,
        StageProgress = Array.Empty<StageProgressFact>(),
        OperationProgress = Array.Empty<OperationProgressFact>(),
        PiInventories = Array.Empty<PiInventoryFact>(),
        XcFacts = Array.Empty<XcFact>(),
        TransitFacts = Array.Empty<InterplantTransitFact>(),
        StagePath = Array.Empty<StagePathFact>(),
        CrossFactoryEdges = Array.Empty<CrossFactoryEdgeFact>(),
        StrongFacts = Array.Empty<ReceivedFact>(),
        WorkOrders = Array.Empty<WorkOrderSnapshotFact>(),
        RoutingOperations = Array.Empty<RoutingOperationFact>(),
        RoutingDependencies = Array.Empty<RoutingDependencyFact>()
    };

    private static FrozenFactParameters Params() => new() { StrategyProfileVersionId = 7 };

    [Fact(DisplayName = "D=0 与 D=NULL 在 dump 里必须可区分（null 不是 0）")]
    public void Dump_DistinguishesNullFromZero()
    {
        var inputs = new List<ProductionInstructionPositionInput>
        {
            Input("PI-ZERO", 1000m, 0m),      // 真实无收讫
            Input("PI-NULL", 1000m, null)     // 源缺失
        };

        var result = PiPositionInputDump.Dump(_root, inputs, Params(), 1, 2, null, DateTime.Now);
        result.IsSuccess.Should().BeTrue(result.FailureReason);

        var json = File.ReadAllText(Path.Combine(result.Directory!, PiPositionInputDump.InputFileName));
        using var doc = JsonDocument.Parse(json);
        var list = doc.RootElement;

        var zero = list[0].GetProperty("ErpReceivedQty");
        var nul = list[1].GetProperty("ErpReceivedQty");

        zero.ValueKind.Should().Be(JsonValueKind.Number);
        zero.GetDecimal().Should().Be(0m);
        nul.ValueKind.Should().Be(JsonValueKind.Null,
            "D=NULL 表示源缺失，必须原样落成 null，不能序列化成 0");
    }

    [Fact(DisplayName = "D>0 与 R 同时落盘：C13 型 N550/D466/R84 的原样输入")]
    public void Dump_CarriesPositiveReceived()
    {
        var inputs = new List<ProductionInstructionPositionInput> { Input("16389478", 84m, 466m) };

        var result = PiPositionInputDump.Dump(_root, inputs, Params(), 999, 999634, null, DateTime.Now);
        result.IsSuccess.Should().BeTrue(result.FailureReason);

        var json = File.ReadAllText(Path.Combine(result.Directory!, PiPositionInputDump.InputFileName));
        using var doc = JsonDocument.Parse(json);
        doc.RootElement[0].GetProperty("ErpReceivedQty").GetDecimal().Should().Be(466m);
        doc.RootElement[0].GetProperty("ErpRemainingQty").GetDecimal().Should().Be(84m);
    }

    [Fact(DisplayName = "dump 的 manifest 行数应包含这两个 PI（不裁剪）")]
    public void Dump_CountsInputs()
    {
        var inputs = new List<ProductionInstructionPositionInput>
        {
            Input("PI-1", 100m, 0m), Input("PI-2", 200m, null)
        };
        var result = PiPositionInputDump.Dump(_root, inputs, Params(), 1, 2, null, DateTime.Now);
        result.InputCount.Should().Be(2);
    }

    // ── 证据产出（默认不跑）：把真实序列化样例落到指定目录，供 L0 追记包引用 ──────────
    //   开启：APS_RECEIVED_DUMP_OUT=<目录>；不设则 Skip。只写文件，不连库、不写业务表。
    [SkippableFact(DisplayName = "产出 Received 序列化样例（默认跳过，APS_RECEIVED_DUMP_OUT 开启）")]
    public void ProduceEvidenceSample()
    {
        var outDir = Environment.GetEnvironmentVariable("APS_RECEIVED_DUMP_OUT");
        Skip.If(string.IsNullOrWhiteSpace(outDir), "未设置 APS_RECEIVED_DUMP_OUT，跳过样例产出。");

        var inputs = new List<ProductionInstructionPositionInput>
        {
            // 三值各一例：真实无收讫(0) / 真实已收讫(466，C13 型) / 源缺失(null)
            Input("PI-ZERO", 1000m, 0m),
            Input("PI-C13", 84m, 466m),
            Input("PI-NULL", 1000m, null)
        };

        var result = PiPositionInputDump.Dump(
            outDir!, inputs, Params(), 999, 999634, null,
            new DateTime(2026, 12, 11, 16, 30, 0));

        result.IsSuccess.Should().BeTrue(result.FailureReason);
        result.Directory.Should().NotBeNullOrEmpty();
        File.Exists(Path.Combine(result.Directory!, PiPositionInputDump.ManifestFileName))
            .Should().BeTrue("manifest 必须随样例一起产出");
    }
}
