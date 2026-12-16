using System.Text.Json;
using LPS.APS.BusinessRules.Calculators;
using LPS.APS.Core.Dto;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LPS.APS.Tests.Position5.Calculators;

/// <summary>
/// 任务B·E2 复算（2026-12-16，Owner 批准"跑吧"）：
/// 从 5 号位镜像导出的 inputs.json（Run999622/PV999745 同切片持久化事实重建，装载语义逐段镜像
/// PeggingOrchestrator r15031 期代码）离线重放 `ProductionInstructionPositionCalculator`，
/// 产出 OP 级 Next/Existing 明细到 outputs.json，用于 10,947 空起点根因终判。
/// 只读：不连库、不写任何业务表；由环境变量 APS_E2_DIR 显式开启，常规回归零影响。
/// </summary>
[Collection("Position5")]
public class E2Run999622ReplayTests
{
    private static readonly JsonSerializerOptions Opts = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString,
    };

    [Fact]
    public void E2_Replay999622_Positions_FromFiles()
    {
        var dir = Environment.GetEnvironmentVariable("APS_E2_DIR");
        if (string.IsNullOrEmpty(dir))
        {
            // 未显式开启 ⇒ 跳过（不算失败，不进常规批）
            return;
        }
        var json = File.ReadAllText(Path.Combine(dir, "inputs.json"));
        using var doc = JsonDocument.Parse(json);
        var inputs = doc.RootElement.GetProperty("inputs")
            .Deserialize<List<ProductionInstructionPositionInput>>(Opts)!;
        var pars = doc.RootElement.GetProperty("parameters")
            .Deserialize<FrozenFactParameters>(Opts)!;
        Assert.True(inputs.Count > 10000, $"inputs 行数异常 {inputs.Count}");

        var calc = new ProductionInstructionPositionCalculator(
            NullLogger<ProductionInstructionPositionCalculator>.Instance);
        var results = calc.CalculateProductionInstructionPositionsAsync(
            inputs, pars, CancellationToken.None).GetAwaiter().GetResult();

        Assert.Equal(inputs.Count, results.Count);
        File.WriteAllText(Path.Combine(dir, "outputs.json"),
            JsonSerializer.Serialize(results, new JsonSerializerOptions
            {
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }));
    }
}
